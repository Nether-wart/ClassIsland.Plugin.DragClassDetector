using ClassIsland.Plugin.DragClassDetector.Audio;
using ClassIsland.Plugin.DragClassDetector.Detection;
using ClassIsland.Plugin.DragClassDetector.Recognition;
using ClassIsland.Plugin.DragClassDetector.Settings;

namespace ClassIsland.Plugin.DragClassDetector.Diagnostics;

/// <summary>回放测试结果。</summary>
public sealed class ReplayResult
{
    public double DragSeconds { get; init; }
    public double? LastMatchSecondsFromBell { get; init; }
    public double PeakZ { get; init; }
    public int WindowCount { get; init; }
    public int HitCount { get; init; }
    public string ProfileName { get; init; } = "";

    public override string ToString() =>
        $"目标={ProfileName} 窗口={WindowCount} 命中={HitCount} 峰值z={PeakZ:F3} 拖堂={DragSeconds:F1}s";
}

/// <summary>
/// 用离线音频回放驱动插件真实的识别与判定代码，用于回归验证与参数调优。
/// 与宿主无关，可被诊断界面或控制台测试程序调用。
/// </summary>
public static class ReplayRunner
{
    public const int SampleRate = 16000;

    /// <summary>
    /// 从若干段「非目标老师」的课堂音频构建 AS-norm 背景集。
    /// 背景集必须包含多个说话人才有效。
    /// </summary>
    public static BackgroundModel BuildBackground(
        string vadModelPath,
        string speakerModelPath,
        TeacherProfile profile,
        IEnumerable<float[]> cohortClips,
        int capacity = 8000,
        int minCount = 500,
        double zThreshold = 3.5,
        double rawThreshold = 0.6)
    {
        var background = new BackgroundModel(capacity, minCount);

        using var engine = new RecognitionEngine(vadModelPath, speakerModelPath, profile, null,
            zThreshold: zThreshold, rawThreshold: rawThreshold);
        engine.WindowScored += score =>
        {
            // 与在线检测同一套规则：只有明显不像目标老师的窗口才吸收，阈值附近的窗口
            // 可能正是目标老师本人的低分片段，收进去会让背景均值向目标质心漂移
            var definitelyNotTarget = score.HasZ
                ? score.Z <= zThreshold - 2.5
                : score.RawCosine <= rawThreshold - 0.15;
            if (!definitelyNotTarget) return;
            if (engine.LastEmbedding is { Length: > 0 } e && !background.IsNearDuplicate(e)) background.Add(e);
        };

        const int chunk = SampleRate / 100;
        foreach (var clip in cohortClips)
        {
            for (var i = 0; i + chunk <= clip.Length; i += chunk)
            {
                var buffer = new float[chunk];
                Array.Copy(clip, i, buffer, 0, chunk);
                engine.Push(buffer);
            }
        }

        return background;
    }

    /// <summary>回放一段音频，返回拖堂判定结果。</summary>
    /// <param name="bellOffsetSeconds">铃声在音频中的位置（秒），只回放该点之后的部分。</param>
    public static ReplayResult Run(
        float[] samples,
        double bellOffsetSeconds,
        TeacherProfile profile,
        DragDetectorSettings settings,
        string vadModelPath,
        string speakerModelPath,
        BackgroundModel? background = null)
    {
        using var engine = new RecognitionEngine(vadModelPath, speakerModelPath, profile, background,
            zThreshold: settings.ZThreshold, rawThreshold: settings.RawThreshold);
        var detector = new DragSessionDetector(settings.BlockSeconds, settings.ZThreshold,
            settings.MinConsecutiveBlocks, settings.RawThreshold);

        var bellTime = new DateTime(2000, 1, 1);
        // 引擎的时间轴从送入的第一个样本算起（这里就是铃声时刻），因此基准为 0
        detector.StartSession(bellTime, 0);

        var windowCount = 0;
        var hitCount = 0;
        engine.WindowScored += score =>
        {
            windowCount++;
            if (score.IsHit(settings.ZThreshold, settings.RawThreshold)) hitCount++;
            detector.OnWindow(score);
        };

        var start = (int)Math.Max(0, bellOffsetSeconds * SampleRate);
        const int chunk = SampleRate / 100;
        for (var i = start; i + chunk <= samples.Length; i += chunk)
        {
            var buffer = new float[chunk];
            Array.Copy(samples, i, buffer, 0, chunk);
            engine.Push(buffer);
        }

        var result = detector.StopSession();
        return new ReplayResult
        {
            DragSeconds = result.DragSeconds,
            LastMatchSecondsFromBell = result.LastMatchTime is { } t ? (t - result.BellTime).TotalSeconds : null,
            PeakZ = result.PeakZ,
            WindowCount = windowCount,
            HitCount = hitCount,
            ProfileName = profile.Name,
        };
    }

    /// <summary>把任意音频文件解码成 16kHz 单声道样本（支持 opus/ogg）。</summary>
    public static float[] LoadAudio(string path, int maxSeconds = AudioFileLoader.DefaultMaxSeconds) =>
        AudioFileLoader.LoadMono16k(path, maxSeconds);
}


