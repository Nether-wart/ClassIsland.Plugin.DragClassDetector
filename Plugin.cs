using ClassIsland.Core.Abstractions;
using ClassIsland.Core.Attributes;
using ClassIsland.Core.Extensions.Registry;
using ClassIsland.Plugin.DragClassDetector.Host;
using ClassIsland.Plugin.DragClassDetector.Storage;
using ClassIsland.Plugin.DragClassDetector.Views;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace ClassIsland.Plugin.DragClassDetector;

[PluginEntrance]
public class Plugin : PluginBase
{
    public override void Initialize(HostBuilderContext context, IServiceCollection services)
    {
        PluginState.ConfigFolder = PluginConfigFolder;
        PluginState.Info = Info;
        PluginState.EnsureFolders();

        // 数据库与检测服务
        services.AddSingleton(_ => new DragDatabase(PluginState.DatabasePath));
        services.AddSingleton<DragMonitorService>();
        services.AddHostedService(provider => provider.GetRequiredService<DragMonitorService>());

        // 桌面小组件
        services.AddSingleton<DragWidgetService>();
        services.AddHostedService(provider => provider.GetRequiredService<DragWidgetService>());

        // 提醒渠道（可在「提醒」设置中单独开关）
        services.AddNotificationProvider<DragNotificationProvider>();

        // 设置页
        services.AddSettingsPage<DragDetectorSettingsPage>();
        services.AddSettingsPage<DragRankingPage>();
    }
}
