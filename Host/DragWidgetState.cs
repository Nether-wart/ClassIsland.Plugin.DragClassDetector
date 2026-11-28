using System.Text.Json;

namespace ClassIsland.Plugin.DragClassDetector.Host;

/// <summary>桌面小组件需要展示的数据快照。</summary>
public sealed record DragWidgetState(
    bool HasData,
    double DragSeconds,
    bool IsLive,
    string TeacherName,
    string SubjectName,
    DateTime? BellTime)
{
    public static DragWidgetState Empty { get; } = new(false, 0, false, "", "", null);
}

/// <summary>用户对拖堂时长的反馈记录，写在插件数据目录下用于后续优化。</summary>
public sealed class DragFeedbackRecord
{
    public DateTime CreatedAt { get; set; } = DateTime.Now;
    public DateTime BellTime { get; set; }
    public string SubjectName { get; set; } = "";
    public string TeacherName { get; set; } = "";
    /// <summary>系统当时给出的拖堂秒数。</summary>
    public double DetectedSeconds { get; set; }
    /// <summary>用户是否认可系统结果。</summary>
    public bool Accurate { get; set; }
    /// <summary>用户填写并采纳的拖堂秒数（认可时为 null）。</summary>
    public double? CorrectedSeconds { get; set; }
    /// <summary>反馈时检测是否仍在运行。</summary>
    public bool WasLive { get; set; }
}

/// <summary>反馈记录的落盘与读取。</summary>
public static class DragFeedbackStore
{
    private static readonly object Sync = new();

    public static string FilePath => Path.Combine(PluginState.ConfigFolder, "feedback.jsonl");

    public static void Append(DragFeedbackRecord record)
    {
        lock (Sync)
        {
            PluginState.EnsureFolders();
            File.AppendAllText(FilePath,
                JsonSerializer.Serialize(record, new JsonSerializerOptions { WriteIndented = false }) + Environment.NewLine);
        }
    }

    public static List<DragFeedbackRecord> Load(int max = 200)
    {
        lock (Sync)
        {
            if (!File.Exists(FilePath)) return [];
            var list = new List<DragFeedbackRecord>();
            foreach (var line in File.ReadLines(FilePath).TakeLast(max))
            {
                try
                {
                    if (JsonSerializer.Deserialize<DragFeedbackRecord>(line) is { } r) list.Add(r);
                }
                catch
                {
                    // 忽略损坏行
                }
            }
            return list;
        }
    }
}
