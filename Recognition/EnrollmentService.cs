using ClassIsland.Plugin.DragClassDetector.Audio;
using SherpaOnnx;

namespace ClassIsland.Plugin.DragClassDetector.Recognition;

/// <summary>
/// 声纹注册：录制一段讲课音频，自动挑选语音最饱满的若干片段，
/// 计算说话人嵌入并生成质心与自校准阈值。
/// </summary>
public sealed class EnrollmentService
{
    public const int SampleRate = 16000;

    /// <param name="deviceId">录音设备 ID。</param>
    /// <param name="gain">输入增益。</param>
    /// <param name="seconds">录制时长（建议 90 秒，可产出 4 段 15 秒样本）。</param>
    /// <param name="segmentSeconds">单段样本长度。</param>
    /// <param name="clipCount">最多取多少段。</param>
    public async Task<TeacherProfile> RecordAndEnrollAsync(
        string? deviceId,
        double gain,
        string name,
        string subject,
        string vadModelPath,
        string speakerModelPath,
        int seconds = 90,
        int segmentSeconds = 15,
        int clipCount = 4,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var samples = await RecordAsync(deviceId, gain, seconds, progress, cancellationToken);
        if (samples.Length < SampleRate * 20)
            throw new InvalidOperationException("录制到的音频太短，请检查麦克风是否正常工作。");

        return EnrollFromSamples(samples, name, subject, vadModelPath, speakerModelPath, segmentSeconds, clipCount, progress);
    }

    /// <summary>录制指定秒数的音频（16kHz 单声道）。</summary>
    public static async Task<float[]> RecordAsync(
        string? deviceId,
        double gain,
        int seconds,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        var collected = new List<float>(SampleRate * Math.Max(seconds, 1));
        var done = new TaskCompletionSource();
        using var source = new WasapiAudioSource(deviceId, gain);

        source.SamplesAvailable += chunk =>
        {
            lock (collected)
            {
                collected.AddRange(chunk);
                if (collected.Count >= SampleRate * seconds) done.TrySetResult();
            }
        };
        source.Failed += ex => done.TrySetException(ex);
        source.Start();

        for (var i = 0; i < seconds * 10 && !done.Task.IsCompleted; i++)
        {
            if (cancellationToken.IsCancellationRequested) break;
            await Task.Delay(100, cancellationToken);
            progress?.Report($"录制中… {i / 10.0:F0} / {seconds} 秒");
        }

        lock (collected)
        {
            return collected.ToArray();
        }
    }

    /// <summary>从已有音频中提取声纹。逻辑与离线评估工具一致。</summary>
    public TeacherProfile EnrollFromSamples(
        float[] samples,
        string name,
        string subject,
        string vadModelPath,
        string speakerModelPath,
        int segmentSeconds = 15,
        int clipCount = 4,
        IProgress<string>? progress = null)
    {
        progress?.Report("正在检测语音区间…");
        var segs = DetectSpeech(samples, vadModelPath);
        if (segs.Count == 0)
            throw new InvalidOperationException("没有检测到语音，请确认录制时有人说话。");

        var mask = new bool[samples.Length];
        foreach (var (start, end) in segs)
        {
            var a = Math.Max(0, start);
            var b = Math.Min(samples.Length, end);
            for (var i = a; i < b; i++) mask[i] = true;
        }

        var windowSamples = segmentSeconds * SampleRate;
        if (windowSamples > samples.Length)
            throw new InvalidOperationException("录制时长不足一个样本窗口。");

        // 1) 候选窗口：先按语音占比粗筛。步长 5 秒，避免候选过于密集
        var candidates = new List<(double Ratio, int Start)>();
        for (var s = 0; s + windowSamples <= samples.Length; s += SampleRate * 5)
        {
            var ratio = SpeechRatio(mask, s, windowSamples);
            if (ratio >= 0.55) candidates.Add((ratio, s));
        }
        if (candidates.Count < clipCount * 2)
        {
            candidates.Clear();
            for (var s = 0; s + windowSamples <= samples.Length; s += SampleRate * 5)
            {
                var ratio = SpeechRatio(mask, s, windowSamples);
                if (ratio >= 0.35) candidates.Add((ratio, s));
            }
        }
        if (candidates.Count < 2)
            throw new InvalidOperationException("有效语音样本太少，请重新录制并保持连续讲话。");

        // 候选过多时均匀抽样，控制特征提取耗时
        const int maxCandidates = 24;
        if (candidates.Count > maxCandidates)
        {
            var step = candidates.Count / (double)maxCandidates;
            candidates = Enumerable.Range(0, maxCandidates)
                .Select(i => candidates[(int)(i * step)])
                .ToList();
        }

        progress?.Report($"正在提取说话人特征（{candidates.Count} 个候选片段）…");
        using var extractor = new SpeakerEmbeddingExtractor(new SpeakerEmbeddingExtractorConfig
        {
            Model = speakerModelPath,
            NumThreads = 1,
            Provider = "cpu",
            Debug = 0,
        });

        var scored = new List<(float[] Embedding, int Start)>();
        foreach (var (_, start) in candidates)
        {
            var buffer = new float[windowSamples];
            Array.Copy(samples, start, buffer, 0, windowSamples);
            var embedding = ComputeEmbedding(extractor, buffer);
            if (embedding.Length > 0) scored.Add((embedding, start));
        }

        if (scored.Count < 2)
            throw new InvalidOperationException("特征提取失败（有效样本不足 2 段），请重试。");

        // 2) 自洽选段：录音开头常常是课前课间噪声，只按语音占比会选到学生说话。
        //    这里迭代收敛到彼此最相似的一组片段，等价于选出属于同一个人的声音。
        //    每轮都必须在**全部候选**里重排：只在上一轮选中的子集里重排的话，
        //    第一次取出的 top-k 就固定了，后续轮次是空转，无法把更相似的候选换进来。
        var all = Enumerable.Range(0, scored.Count).ToList();
        var chosen = all;
        for (var iteration = 0; iteration < 4; iteration++)
        {
            if (chosen.Count <= 1) break;
            var center = Mean(chosen.Select(i => scored[i].Embedding).ToList());
            chosen = all
                .OrderByDescending(i => Cosine(scored[i].Embedding, center))
                .Take(Math.Min(clipCount, all.Count))
                .ToList();
        }
        chosen.Sort();

        var embeddings = chosen.Select(i => scored[i].Embedding).ToList();

        if (embeddings.Count < 2)
            throw new InvalidOperationException("特征提取失败（有效样本不足 2 段），请重试。");

        var centroid = Mean(embeddings);

        // 3) 留一法估计注册质量与初始阈值
        var loo = new List<double>();
        for (var i = 0; i < embeddings.Count; i++)
        {
            var others = embeddings.Where((_, j) => j != i).ToList();
            if (others.Count == 0) continue;
            loo.Add(Cosine(embeddings[i], Mean(others)));
        }

        var mean = loo.Count > 0 ? loo.Average() : 0;
        var sd = loo.Count > 1 ? Math.Sqrt(loo.Select(x => (x - mean) * (x - mean)).Average()) : 0;

        return new TeacherProfile
        {
            Name = string.IsNullOrWhiteSpace(name) ? "未命名老师" : name.Trim(),
            Subject = subject?.Trim() ?? "",
            Centroid = centroid,
            ClipCount = embeddings.Count,
            LeaveOneOutMean = Math.Round(mean, 4),
            LeaveOneOutSd = Math.Round(sd, 4),
            SuggestedThreshold = Math.Round(Math.Clamp(mean - 3 * sd, 0.25, 0.55), 4),
            CreatedAt = DateTime.Now,
        };
    }

    private static List<(int Start, int End)> DetectSpeech(float[] samples, string vadModelPath)
    {
        var config = new VadModelConfig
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

        using var vad = new VoiceActivityDetector(config, 60f);
        var result = new List<(int, int)>();

        void Drain()
        {
            while (!vad.IsEmpty())
            {
                var seg = vad.Front();
                result.Add(((int)seg.Start, (int)(seg.Start + seg.Samples.Length)));
                vad.Pop();
            }
        }

        const int chunk = 1600;
        for (var offset = 0; offset < samples.Length; offset += chunk)
        {
            var length = Math.Min(chunk, samples.Length - offset);
            var buffer = new float[length];
            Array.Copy(samples, offset, buffer, 0, length);
            vad.AcceptWaveform(buffer);
            Drain();
        }
        vad.Flush();
        Drain();
        return result;
    }

    private static double SpeechRatio(bool[] mask, int start, int length)
    {
        var a = Math.Max(0, start);
        var b = Math.Min(mask.Length, start + length);
        if (b <= a) return 0;
        var count = 0;
        for (var i = a; i < b; i++)
            if (mask[i])
                count++;
        return (double)count / length;
    }

    private static float[] ComputeEmbedding(SpeakerEmbeddingExtractor extractor, float[] samples)
    {
        using var stream = extractor.CreateStream();
        stream.AcceptWaveform(SampleRate, samples);
        stream.InputFinished();
        if (!extractor.IsReady(stream)) return [];
        return Normalize(extractor.Compute(stream));
    }

    private static float[] Normalize(float[] v)
    {
        double sum = 0;
        foreach (var x in v) sum += (double)x * x;
        var norm = Math.Sqrt(sum);
        if (norm < 1e-9) return [];
        var r = new float[v.Length];
        for (var i = 0; i < v.Length; i++) r[i] = (float)(v[i] / norm);
        return r;
    }

    private static float[] Mean(List<float[]> list)
    {
        var acc = new float[list[0].Length];
        foreach (var e in list)
            for (var i = 0; i < acc.Length; i++)
                acc[i] += e[i];
        for (var i = 0; i < acc.Length; i++) acc[i] /= list.Count;
        return Normalize(acc);
    }

    private static double Cosine(float[] a, float[] b)
    {
        double sum = 0;
        var n = Math.Min(a.Length, b.Length);
        for (var i = 0; i < n; i++) sum += (double)a[i] * b[i];
        return sum;
    }
}

