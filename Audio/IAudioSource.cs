namespace ClassIsland.Plugin.DragClassDetector.Audio;

/// <summary>
/// 检测管线的音频输入源。正式运行使用 WASAPI 采集，验证时可以换成文件回放。
/// </summary>
public interface IAudioSource : IDisposable
{
    /// <summary>每 10ms 触发一次，参数为 16kHz 单声道样本。</summary>
    event Action<float[]>? SamplesAvailable;

    /// <summary>采集过程中的错误。</summary>
    event Action<Exception>? Failed;

    /// <summary>设备/输入源的显示名，用于日志。</summary>
    string DeviceName { get; }

    void Start();
}
