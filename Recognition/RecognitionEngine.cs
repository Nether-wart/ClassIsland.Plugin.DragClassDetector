using SherpaOnnx;

namespace ClassIsland.Plugin.DragClassDetector.Recognition;

/// <summary>一次滑窗打分的结果。</summary>
public readonly record struct WindowScore(
    double TimeSeconds,
    double RawCosine,
    double Z,
    bool HasZ,
    double SpeechRatio)
{
    /// <summary>是否判定为“目标老师正在说话”。</summary>
    public bool IsHit(double zThreshold, double rawThreshold) => HasZ ? Z >= zThreshold : RawCosine >= rawThreshold;
}

/// <summary>
/// 流式识别引擎：VAD 判断有没有人说话，再对 2 秒窗口提取说话人嵌入，
/// 与目标老师质心求余弦，并用背景集归一化成 z 分数。
/// </summary>
/// <remarks>
/// 参数来自真实课堂录音评估：2s 窗口 / 0.5s 跳、窗口内语音占比 ≥ 0.6 才评估。
/// CPU 约单核 8%，内存约 190MB（含模型）。
/// </remarks>
public sealed class RecognitionEngine : IDisposable
{
    public const int SampleRate = 16000;

    private const int WindowSamples = SampleRate * 2;        // 2s 分析窗
    private const int HopSamples = SampleRate / 2;           // 0.5s 跳
    private const int FlagPeriodMs = 100;                    // 语音标志分辨率
    private const int FlagCount = 20;                        // 覆盖 2s
    private const double MinSpeechRatio = 0.6;

    /// <summary>没有 z 分数时，原始余弦要比判定阈值低多少才允许进背景集。</summary>
    private const double BackgroundRawMargin = 0.15;

    /// <summary>z 通路允许进背景集的余量：判定阈值下方 2.5 个标准差以内一律视为“疑似目标”。</summary>
    private const double BackgroundZBandWidth = 2.5;

    private readonly VoiceActivityDetector _vad;
    private readonly SpeakerEmbeddingExtractor _extractor;
    private readonly TeacherProfile _profile;
    private readonly BackgroundModel? _background;
    private readonly double _zThreshold;
    private readonly double _rawThreshold;

    /// <summary>
    /// 保护原生对象（VAD / 嵌入提取器）的并发访问：识别线程正在调用原生 API 时，
    /// 另一线程的 Dispose 必须等它退出，否则是 native 层 use-after-free。
    /// </summary>
    private readonly object _nativeSync = new();

    private readonly float[] _ring = new float[WindowSamples];
    private readonly bool[] _speechFlags = new bool[FlagCount];
    private readonly float[] _windowBuffer = new float[WindowSamples];

    private int _ringPosition;
    private int _flagPosition;
    private int _msSinceFlag;
    private int _hopCounter;
    private long _totalSamples;
    private bool _drainingVad;
    private bool _disposed;

    public RecognitionEngine(
        string vadModelPath,
        string speakerModelPath,
        TeacherProfile profile,
        BackgroundModel? background,
        double zThreshold = 3.5,
        double rawThreshold = 0.60)
    {
        _profile = profile;
        _background = background;
        _zThreshold = zThreshold;
        _rawThreshold = rawThreshold;

        var vadConfig = new VadModelConfig
        {
            SileroVad = new SileroVadModelConfig
            {
                Model = vadModelPath,
                Threshold = 0.5f,
                MinSilenceDuration = 0.5f,
                MinSpeechDuration = 0.25f,
                WindowSize = 512,
                MaxSpeechDuration = 20f,
            },
            SampleRate = SampleRate,
            NumThreads = 1,
            Provider = "cpu",
            Debug = 0,
        };
        _vad = new VoiceActivityDetector(vadConfig, 120f);

        _extractor = new SpeakerEmbeddingExtractor(new SpeakerEmbeddingExtractorConfig
        {
            Model = speakerModelPath,
            NumThreads = 1,
            Provider = "cpu",
            Debug = 0,
        });
    }

    /// <summary>嵌入维度。</summary>
    public int Dimension => _extractor.Dim;

    /// <summary>每完成一个窗口的机会触发一次。</summary>
    public event Action<WindowScore>? WindowScored;

    /// <summary>最近一次窗口的说话人嵌入（L2 归一化）。</summary>
    public float[]? LastEmbedding { get; private set; }

    /// <summary>最近一次窗口得分。</summary>
    public WindowScore? LastScore { get; private set; }

    /// <summary>送入音频（建议每次 10ms = 160 个样本，采样率 16kHz 单声道）。</summary>
    public void Push(ReadOnlySpan<float> samples)
    {
        if (samples.Length == 0) return;

        var chunk = samples.ToArray();
        List<WindowScore>? scored = null;

        // 原生调用都在锁内完成；Dispose 会等当前批次处理完再释放，避免释放到一半的 native 对象
        lock (_nativeSync)
        {
            if (_disposed) return;

            _vad.AcceptWaveform(chunk);
            DrainVadSegments();

            foreach (var sample in samples)
            {
                _ring[_ringPosition] = sample;
                _ringPosition = (_ringPosition + 1) % WindowSamples;
                _totalSamples++;
                _msSinceFlag++;
                _hopCounter++;

                if (_msSinceFlag >= SampleRate / 1000 * FlagPeriodMs)
                {
                    _msSinceFlag = 0;
                    _speechFlags[_flagPosition] = _vad.IsSpeechDetected();
                    _flagPosition = (_flagPosition + 1) % FlagCount;
                }

                if (_hopCounter >= HopSamples)
                {
                    _hopCounter = 0;
                    // 一次 Push 可能跨过多个 hop（调用方送入了更长的缓冲），全部保留
                    if (EvaluateWindow() is { } window) (scored ??= []).Add(window);
                }
            }
        }

        // 事件在锁外触发：订阅方（判定、组件的提醒）可能耗时，不应阻塞 Dispose。
        // 离开锁之后引擎可能已被释放、会话已被替换，旧会话时间轴上的得分不能再用
        if (scored == null || _disposed) return;
        foreach (var score in scored) WindowScored?.Invoke(score);
    }

    /// <summary>VoiceActivityDetector 会把语音段排在内部队列里，必须及时取出，否则内存持续增长。</summary>
    private void DrainVadSegments()
    {
        if (_drainingVad) return;
        _drainingVad = true;
        try
        {
            while (!_vad.IsEmpty())
            {
                _vad.Front();
                _vad.Pop();
            }
        }
        finally
        {
            _drainingVad = false;
        }
    }

    private WindowScore? EvaluateWindow()
    {
        var speechCount = 0;
        foreach (var f in _speechFlags)
            if (f)
                speechCount++;
        var ratio = (double)speechCount / FlagCount;
        if (ratio < MinSpeechRatio) return null;

        // 环形缓冲区按时间顺序展开
        var tail = WindowSamples - _ringPosition;
        Array.Copy(_ring, _ringPosition, _windowBuffer, 0, tail);
        Array.Copy(_ring, 0, _windowBuffer, tail, _ringPosition);

        var embedding = ComputeEmbedding(_windowBuffer);
        if (embedding.Length == 0) return null;

        double raw = 0;
        var dim = Math.Min(embedding.Length, _profile.Centroid.Length);
        for (var i = 0; i < dim; i++) raw += (double)embedding[i] * _profile.Centroid[i];

        double z = 0;
        var hasZ = _background != null && _background.TryNormalize(embedding, (float)raw, out z);
        var score = new WindowScore(_totalSamples / (double)SampleRate, raw, z, hasZ, ratio);
        LastScore = score;
        LastEmbedding = embedding;

        // 背景集只吸收「明显不像目标老师」的语音。
        // 早期实现是「只要不是命中就吸收」，但目标老师自己的低分窗口（z 2~3.5）也在其中：
        // 这些样本会把背景均值拉向目标质心，z 逐节下降，实测一节 6 分钟的课就能让命中率从 75% 掉到 0。
        // 因此要求分数明显低于阈值，并且不与已有样本重复，避免同一句话占满名额。
        var definitelyNotTarget = hasZ
            ? z <= _zThreshold - BackgroundZBandWidth
            : raw <= _rawThreshold - BackgroundRawMargin;
        if (definitelyNotTarget && _background is { } background && !background.IsNearDuplicate(embedding))
            background.Add(embedding);

        return score;
    }

    private float[] ComputeEmbedding(float[] samples)
    {
        try
        {
            using var stream = _extractor.CreateStream();
            stream.AcceptWaveform(SampleRate, samples);
            stream.InputFinished();
            if (!_extractor.IsReady(stream)) return [];
            var raw = _extractor.Compute(stream);
            return Normalize(raw);
        }
        catch
        {
            return [];
        }
    }

    private static float[] Normalize(float[] v)
    {
        double sum = 0;
        foreach (var x in v) sum += (double)x * x;
        var norm = Math.Sqrt(sum);
        if (norm < 1e-9) return [];
        var result = new float[v.Length];
        for (var i = 0; i < v.Length; i++) result[i] = (float)(v[i] / norm);
        return result;
    }

    public void Dispose()
    {
        lock (_nativeSync)
        {
            if (_disposed) return;
            _disposed = true;

            try
            {
                _vad.Dispose();
            }
            catch
            {
                // 忽略
            }

            try
            {
                _extractor.Dispose();
            }
            catch
            {
                // 忽略
            }
        }
    }
}

