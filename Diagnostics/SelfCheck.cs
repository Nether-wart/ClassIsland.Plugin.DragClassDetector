using SherpaOnnx;

namespace ClassIsland.Plugin.DragClassDetector.Diagnostics;

/// <summary>
/// 模型与原生库自检。不依赖 ClassIsland.Core，可在插件程序集加载后直接调用，
/// 用于验证 sherpa-onnx 原生库是否已随插件正确部署。
/// </summary>
public static class SelfCheck
{
    /// <summary>对当前实际使用的模型目录做自检。</summary>
    public static string Run() => Run(PluginState.ResolvedModelsFolder);

    public static string Run(string modelsFolder)
    {
        var vadPath = Path.Combine(modelsFolder, PluginState.VadModelFileName);
        var svPath = Path.Combine(modelsFolder, PluginState.SpeakerModelFileName);

        var lines = new List<string>();
        lines.Add($"模型目录：{modelsFolder}");
        lines.Add($"{(File.Exists(vadPath) ? "✓" : "✗")} silero_vad.int8.onnx");
        lines.Add($"{(File.Exists(svPath) ? "✓" : "✗")} campplus_zh_en.onnx");

        if (!File.Exists(vadPath) || !File.Exists(svPath))
            return string.Join('\n', lines) + "\n模型缺失，跳过原生库检查。";

        try
        {
            var config = new VadModelConfig
            {
                SileroVad = new SileroVadModelConfig
                {
                    Model = vadPath,
                    Threshold = 0.5f,
                    MinSilenceDuration = 0.5f,
                    MinSpeechDuration = 0.25f,
                    WindowSize = 512,
                    MaxSpeechDuration = 20f,
                },
                SampleRate = 16000,
                NumThreads = 1,
                Provider = "cpu",
                Debug = 0,
            };
            using (var vad = new VoiceActivityDetector(config, 10f))
            {
                vad.AcceptWaveform(new float[16000]);
                lines.Add("✓ VAD 原生库加载并推入 1 秒静音");
            }

            using (var extractor = new SpeakerEmbeddingExtractor(new SpeakerEmbeddingExtractorConfig
                   {
                       Model = svPath,
                       NumThreads = 1,
                       Provider = "cpu",
                       Debug = 0,
                   }))
            {
                lines.Add($"✓ 说话人嵌入模型加载，维度 {extractor.Dim}");
            }

            lines.Add("结论：原生库与模型可用。");
        }
        catch (Exception ex)
        {
            lines.Add($"✗ 失败：{ex.GetType().Name}: {ex.Message}");
        }

        return string.Join('\n', lines);
    }
}
