using System.Text;
using System.Text.Json;

namespace ClassIsland.Plugin.DragClassDetector.Settings;

/// <summary>
/// 设置的读写与全局单例访问。插件内各服务都通过 <see cref="Current"/> 读取设置，
/// 修改后调用 <see cref="Save"/> 落盘。
/// </summary>
public static class SettingsStore
{
    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    private static readonly object Sync = new();

    private static DragDetectorSettings? _current;

    /// <summary>当前设置。首次访问时从磁盘加载。</summary>
    public static DragDetectorSettings Current
    {
        get
        {
            lock (Sync)
            {
                if (_current != null) return _current;
                _current = Load();
                return _current;
            }
        }
    }

    /// <summary>设置变更事件，用于让宿主服务热更新。</summary>
    public static event EventHandler? Changed;

    private static DragDetectorSettings Load()
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(PluginState.ConfigFolder) && File.Exists(PluginState.SettingsPath))
            {
                var json = File.ReadAllText(PluginState.SettingsPath);
                if (JsonSerializer.Deserialize<DragDetectorSettings>(json, Options) is { } loaded)
                    return loaded;
            }
        }
        catch
        {
            // 设置损坏时退回默认值，避免插件整体不可用
        }
        return new DragDetectorSettings();
    }

    public static void Save()
    {
        lock (Sync)
        {
            if (string.IsNullOrWhiteSpace(PluginState.ConfigFolder)) return;
            PluginState.EnsureFolders();

            // 原子写：避免进程中断留下半截 JSON，导致下次启动静默退回默认设置
            var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Current, Options));
            Storage.AtomicFile.Write(PluginState.SettingsPath, stream => stream.Write(bytes, 0, bytes.Length));
        }
        Changed?.Invoke(null, EventArgs.Empty);
    }

    /// <summary>替换当前设置并落盘。</summary>
    public static void Update(DragDetectorSettings settings)
    {
        lock (Sync)
        {
            _current = settings;
        }
        Save();
    }
}
