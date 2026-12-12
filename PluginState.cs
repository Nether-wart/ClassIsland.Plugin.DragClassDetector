namespace ClassIsland.Plugin.DragClassDetector;

/// <summary>
/// 插件级共享状态。插件初始化时由 <see cref="Plugin"/> 填充。
/// </summary>
public static class PluginState
{
    public const string VadModelFileName = "silero_vad.int8.onnx";
    public const string SpeakerModelFileName = "campplus_zh_en.onnx";

    /// <summary>
    /// 插件设置目录（由宿主注入），数据库、背景集、声纹档案放在这里。
    /// </summary>
    public static string ConfigFolder { get; internal set; } = "";

    /// <summary>
    /// 插件信息。
    /// </summary>
    public static object? Info { get; internal set; }

    /// <summary>插件安装目录（.cipx 解包后的目录），随包分发的模型在这里。</summary>
    public static string PluginDirectory =>
        Path.GetDirectoryName(typeof(PluginState).Assembly.Location) is { Length: > 0 } dir
            ? dir
            : AppContext.BaseDirectory;

    /// <summary>随插件分发的内置模型目录。</summary>
    public static string BundledModelsFolder => Path.Combine(PluginDirectory, "models");

    /// <summary>设置目录下的模型覆盖目录（用户可放同名文件替换内置模型）。</summary>
    public static string ModelsFolder => Path.Combine(ConfigFolder, "models");

    /// <summary>实际使用的模型目录：覆盖目录优先，没有则退回内置模型。</summary>
    public static string ResolvedModelsFolder
    {
        get
        {
            if (HasModels(ModelsFolder)) return ModelsFolder;
            if (HasModels(BundledModelsFolder)) return BundledModelsFolder;
            return ModelsFolder;
        }
    }

    /// <summary>当前使用的 VAD 模型路径。</summary>
    public static string VadModelPath => Path.Combine(ResolvedModelsFolder, VadModelFileName);

    /// <summary>当前使用的说话人模型路径。</summary>
    public static string SpeakerModelPath => Path.Combine(ResolvedModelsFolder, SpeakerModelFileName);

    /// <summary>模型是否齐备。</summary>
    public static bool ModelsAvailable => File.Exists(VadModelPath) && File.Exists(SpeakerModelPath);

    /// <summary>当前模型来源描述。</summary>
    public static string ModelSourceText =>
        ModelsAvailable
            ? (string.Equals(ResolvedModelsFolder, BundledModelsFolder, StringComparison.OrdinalIgnoreCase)
                ? "内置模型（随插件分发）"
                : "设置目录中的覆盖模型")
            : "缺失";

    public static string ProfilesFolder => Path.Combine(ConfigFolder, "profiles");

    public static string DatabasePath => Path.Combine(ConfigFolder, "dragclass.db");

    public static string SettingsPath => Path.Combine(ConfigFolder, "settings.json");

    /// <summary>某位老师的 AS-norm 背景集文件，随档案一起改名/删除。</summary>
    public static string BackgroundPath(string teacherId) =>
        Path.Combine(ConfigFolder, $"background_{teacherId}.bin");

    /// <summary>旧版全局背景集（升级前的单文件），仅作冷启动种子。</summary>
    public static string LegacyBackgroundPath => Path.Combine(ConfigFolder, "background.bin");

    private static bool HasModels(string folder) =>
        File.Exists(Path.Combine(folder, VadModelFileName)) &&
        File.Exists(Path.Combine(folder, SpeakerModelFileName));

    public static void EnsureFolders()
    {
        if (string.IsNullOrWhiteSpace(ConfigFolder)) return;
        Directory.CreateDirectory(ConfigFolder);
        Directory.CreateDirectory(ModelsFolder);
        Directory.CreateDirectory(ProfilesFolder);
    }
}
