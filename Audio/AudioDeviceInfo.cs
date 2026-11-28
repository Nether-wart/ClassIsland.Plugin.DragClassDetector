namespace ClassIsland.Plugin.DragClassDetector.Audio;

/// <summary>一个可用的录音设备。</summary>
public sealed class AudioDeviceInfo(string id, string name)
{
    public string Id { get; } = id;

    public string Name { get; } = name;

    public override string ToString() => Name;
}
