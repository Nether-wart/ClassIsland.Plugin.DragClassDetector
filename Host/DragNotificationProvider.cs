using ClassIsland.Core.Abstractions.Services.NotificationProviders;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Models.Notification;

namespace ClassIsland.Plugin.DragClassDetector.Host;

/// <summary>拖堂事件通知的参数。</summary>
public sealed class DragNoticeEventArgs(string title, string message) : EventArgs
{
    public string Title { get; } = title;

    public string Message { get; } = message;
}

/// <summary>
/// 插件内部的事件总线。使用静态事件是为了避免「提醒提供方由宿主通过注册表创建」
/// 与「监视服务由 DI 创建」两套实例之间的耦合。
/// </summary>
public static class DragEvents
{
    public static event EventHandler<DragNoticeEventArgs>? NoticeRequested;

    public static void RequestNotice(string title, string message) =>
        NoticeRequested?.Invoke(null, new DragNoticeEventArgs(title, message));
}

/// <summary>
/// 拖堂提醒提供方。注册后可在「提醒」设置中看到独立渠道并单独开关。
/// </summary>
[NotificationProviderInfo("6B1D4C2E-6F1A-4C2B-9F0E-2A5B7C8D9E01", "拖堂提醒",
    "\uE7BA", "在老师拖堂达到设定时长时发出提醒。")]
[NotificationChannelInfo("9F3E5A71-2B4C-4D8E-A1F6-7C3D9B2E5A02", "拖堂提醒",
    description: "检测到任课老师拖堂超过设定时长时提醒。")]
public sealed class DragNotificationProvider : NotificationProviderBase, IDisposable
{
    private static readonly object Sync = new();

    /// <summary>当前生效的提供方实例。宿主可能重建 provider，保留多份订阅会导致重复提醒。</summary>
    private static DragNotificationProvider? _active;

    public DragNotificationProvider()
    {
        lock (Sync)
        {
            if (_active is { } previous && !ReferenceEquals(previous, this))
                DragEvents.NoticeRequested -= previous.OnNoticeRequested;

            _active = this;
            DragEvents.NoticeRequested -= OnNoticeRequested;
            DragEvents.NoticeRequested += OnNoticeRequested;
        }
    }

    private void OnNoticeRequested(object? sender, DragNoticeEventArgs e)
    {
        try
        {
            ShowNotification(new NotificationRequest
            {
                MaskContent = NotificationContent.CreateSimpleTextContent(e.Title),
                OverlayContent = NotificationContent.CreateSimpleTextContent(e.Message),
            });
        }
        catch
        {
            // 提醒失败不应影响检测流程
        }
    }

    public void Dispose()
    {
        lock (Sync)
        {
            DragEvents.NoticeRequested -= OnNoticeRequested;
            if (ReferenceEquals(_active, this)) _active = null;
        }
    }
}
