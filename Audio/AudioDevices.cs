using NAudio.CoreAudioApi;

namespace ClassIsland.Plugin.DragClassDetector.Audio;

/// <summary>基于 NAudio WASAPI 的录音设备枚举与打开。</summary>
public static class AudioDevices
{
    private static readonly object Sync = new();
    private static MMDeviceEnumerator? _enumerator;

    private static MMDeviceEnumerator Enumerator
    {
        get
        {
            lock (Sync)
            {
                // 枚举器在插件生命周期内复用，避免频繁创建 COM 对象
                _enumerator ??= new MMDeviceEnumerator();
                return _enumerator;
            }
        }
    }

    /// <summary>枚举所有处于活动状态的录音设备。</summary>
    public static List<AudioDeviceInfo> Enumerate()
    {
        var list = new List<AudioDeviceInfo>();
        try
        {
            lock (Sync)
            {
                foreach (var device in Enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
                {
                    try
                    {
                        list.Add(new AudioDeviceInfo(device.ID, device.FriendlyName));
                    }
                    finally
                    {
                        device.Dispose();
                    }
                }
            }
        }
        catch
        {
            // 没有可用录音设备（或系统不允许访问）时返回空列表，由界面提示
        }
        return list;
    }

    /// <summary>按 ID 打开设备；ID 为空或找不到时退回系统默认录音设备。</summary>
    public static MMDevice? Open(string? deviceId)
    {
        try
        {
            lock (Sync)
            {
                if (!string.IsNullOrWhiteSpace(deviceId))
                {
                    foreach (var device in Enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
                    {
                        if (string.Equals(device.ID, deviceId, StringComparison.OrdinalIgnoreCase))
                            return device;
                        device.Dispose();
                    }
                }

                return Enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia)
                    ? Enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia)
                    : null;
            }
        }
        catch
        {
            return null;
        }
    }

    /// <summary>取系统默认录音设备的名字，用于界面回显。</summary>
    public static string GetDefaultDeviceName()
    {
        try
        {
            lock (Sync)
            {
                if (!Enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia)) return "";
                using var device = Enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Multimedia);
                return device.FriendlyName;
            }
        }
        catch
        {
            return "";
        }
    }
}
