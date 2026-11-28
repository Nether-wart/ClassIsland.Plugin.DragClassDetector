using Avalonia.Threading;
using ClassIsland.Plugin.DragClassDetector.Settings;
using ClassIsland.Plugin.DragClassDetector.Views;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClassIsland.Plugin.DragClassDetector.Host;

/// <summary>
/// 桌面小组件的生命周期管理：按设置创建/关闭窗口，并响应设置变更。
/// </summary>
public sealed class DragWidgetService(ILogger<DragWidgetService> logger) : IHostedService
{
    private DragWidgetWindow? _window;
    private bool _started;

    /// <summary>小组件是否正在显示。</summary>
    public bool IsVisible => _window != null;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _started = true;
        SettingsStore.Changed += OnSettingsChanged;

        Dispatcher.UIThread.Post(ApplySettings);

        // 开发用：DRAGCLASS_WIDGET_PREVIEW=1 时以预览数据启动小组件（等待依赖服务就绪）
        if (Environment.GetEnvironmentVariable("DRAGCLASS_WIDGET_PREVIEW") == "1")
        {
            _ = Task.Run(async () =>
            {
                for (var i = 0; i < 40; i++)
                {
                    await Task.Delay(250);
                    var monitor = ClassIsland.Shared.IAppHost.TryGetService<DragMonitorService>();
                    if (monitor == null) continue;
                    Dispatcher.UIThread.Post(() =>
                    {
                        monitor.StartWidgetPreview();
                        ApplySettings();
                    });
                    return;
                }
            });
        }
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _started = false;
        SettingsStore.Changed -= OnSettingsChanged;
        Dispatcher.UIThread.Post(CloseWindow);
        return Task.CompletedTask;
    }

    private void OnSettingsChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(ApplySettings);

    private void ApplySettings()
    {
        if (!_started) return;

        var enabled = SettingsStore.Current.EnableWidget;
        if (enabled && _window == null) OpenWindow();
        else if (!enabled && _window != null) CloseWindow();
    }

    private void OpenWindow()
    {
        try
        {
            var window = new DragWidgetWindow();
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(_window, window)) _window = null;
            };
            window.Show();
            _window = window;
            logger.LogInformation("[拖堂检测] 桌面小组件已显示");
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "[拖堂检测] 打开桌面小组件失败");
        }
    }

    private void CloseWindow()
    {
        try
        {
            _window?.Close();
        }
        catch
        {
            // 忽略关闭异常
        }
        finally
        {
            _window = null;
        }
    }
}


