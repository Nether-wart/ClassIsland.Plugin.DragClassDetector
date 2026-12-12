using System.Text;
using Avalonia.Controls;
using Avalonia.Interactivity;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;
using ClassIsland.Plugin.DragClassDetector.Host;
using ClassIsland.Plugin.DragClassDetector.Settings;
using ClassIsland.Plugin.DragClassDetector.Storage;
using ClassIsland.Shared;

namespace ClassIsland.Plugin.DragClassDetector.Views;

/// <summary>拖堂排行与检测状态页。</summary>
[SettingsPageInfo("classisland.dragclass.ranking", "拖堂排行")]
public partial class DragRankingPage : SettingsPageBase
{
    private static readonly (string Label, int Days)[] Periods =
    [
        ("最近 7 天", 7),
        ("最近 30 天", 30),
        ("最近 90 天", 90),
        ("全部", 3650),
    ];

    public DragRankingPage()
    {
        InitializeComponent();

        PeriodCombo.ItemsSource = Periods.Select(p => p.Label).ToList();
        PeriodCombo.SelectedIndex = 1;

        RefreshStatus();
        Refresh();
    }

    private static DragDatabase? Database
    {
        get
        {
            try
            {
                return IAppHost.TryGetService<DragDatabase>();
            }
            catch
            {
                return null;
            }
        }
    }

    private static DragMonitorService? Monitor
    {
        get
        {
            try
            {
                return IAppHost.TryGetService<DragMonitorService>();
            }
            catch
            {
                return null;
            }
        }
    }

    private void RefreshStatus()
    {
        var monitor = Monitor;
        if (monitor == null)
        {
            StatusText.Text = "检测服务未就绪。";
            return;
        }

        StatusText.Text = monitor.IsRunning
            ? "状态：正在检测（课间）"
            : "状态：空闲（等待下课）";

        var score = monitor.LastScore;
        var scoreText = score is { } s
            ? $"最近窗口：z = {(s.HasZ ? s.Z.ToString("F2") : "—")}，原始余弦 {s.RawCosine:F3}，语音占比 {s.SpeechRatio:P0}"
            : "最近窗口：尚无数据";

        var result = monitor.LastResult;
        if (result != null)
        {
            scoreText += $"\n上一节课：拖堂 {(int)result.DragSeconds / 60} 分 {(int)result.DragSeconds % 60} 秒";
        }

        var minCount = SettingsStore.Current.BackgroundMinCount;
        var count = monitor.BackgroundCount;
        ScoreText.Text = $"背景集：{count} 条" +
                         (count < minCount ? $"（不足 {minCount} 条，暂用原始余弦判定）" : "（已启用归一化）") +
                         $"\n{scoreText}";
    }

    private int CurrentDays =>
        PeriodCombo.SelectedIndex >= 0 && PeriodCombo.SelectedIndex < Periods.Length
            ? Periods[PeriodCombo.SelectedIndex].Days
            : 30;

    private void Refresh()
    {
        RefreshStatus();

        var db = Database;
        if (db == null)
        {
            RankingList.ItemsSource = new List<string> { "数据库未就绪。" };
            RecentList.ItemsSource = new List<string>();
            return;
        }

        try
        {
            var days = CurrentDays;
            var ranking = db.RankingByTeacher(days);
            RankingList.ItemsSource = ranking.Count == 0
                ? new List<string> { $"最近 {days} 天没有记录。" }
                : ranking.Select((r, i) =>
                    $"{i + 1,2}. {r.Teacher}     {r.Count,3} 次    合计 {FormatSeconds(r.TotalSeconds),10}    最长 {FormatSeconds(r.MaxSeconds)}"
                ).ToList();

            var recent = db.QueryRecent(days, 200);
            RecentList.ItemsSource = recent.Count == 0
                ? new List<string> { $"最近 {days} 天没有记录。" }
                : recent.Select(r =>
                    $"{r.BellTime:MM-dd HH:mm}  {r.SubjectName,-6}  {r.TeacherName,-6}  拖堂 {FormatSeconds(r.DragSeconds),10}  峰值 z {r.PeakZ:F2}"
                ).ToList();
        }
        catch (Exception ex)
        {
            RankingList.ItemsSource = new List<string> { $"查询失败：{ex.Message}" };
            RecentList.ItemsSource = new List<string>();
        }
    }

    private void RefreshButton_OnClick(object? sender, RoutedEventArgs e) => Refresh();

    private void ExportButton_OnClick(object? sender, RoutedEventArgs e)
    {
        var db = Database;
        if (db == null)
        {
            ExportStatusText.Text = "数据库未就绪。";
            return;
        }

        try
        {
            var records = db.QueryRecent(CurrentDays, 100000);
            var path = Path.Combine(PluginState.ConfigFolder, $"drag_export_{DateTime.Now:yyyyMMdd_HHmmss}.csv");

            var sb = new StringBuilder();
            sb.AppendLine("id,bell_time,last_match_time,drag_seconds,subject,teacher,peak_z");
            foreach (var r in records)
            {
                sb.AppendLine(string.Join(',',
                    r.Id,
                    r.BellTime.ToString("yyyy-MM-dd HH:mm:ss"),
                    r.LastMatchTime?.ToString("yyyy-MM-dd HH:mm:ss") ?? "",
                    r.DragSeconds.ToString("F1"),
                    Escape(r.SubjectName),
                    Escape(r.TeacherName),
                    r.PeakZ.ToString("F3")));
            }

            File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
            ExportStatusText.Text = $"已导出 {records.Count} 条到 {path}";
        }
        catch (Exception ex)
        {
            ExportStatusText.Text = $"导出失败：{ex.Message}";
        }
    }

    private static string Escape(string value) =>
        value.Contains(',') || value.Contains('"')
            ? $"\"{value.Replace("\"", "\"\"")}\""
            : value;

    private static string FormatSeconds(double seconds)
    {
        var span = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return span.TotalHours >= 1
            ? $"{(int)span.TotalHours}:{span.Minutes:00}:{span.Seconds:00}"
            : $"{span.Minutes} 分 {span.Seconds} 秒";
    }
}
