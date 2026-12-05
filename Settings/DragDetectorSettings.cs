namespace ClassIsland.Plugin.DragClassDetector.Settings;

/// <summary>
/// 拖堂检测插件设置。序列化为插件目录下的 settings.json。
/// </summary>
public class DragDetectorSettings
{
    /// <summary>是否启用检测。</summary>
    public bool IsEnabled { get; set; }

    /// <summary>采集设备 ID（WASAPI 端点 ID）。为空表示使用系统默认输入设备。</summary>
    public string MicrophoneDeviceId { get; set; } = "";

    /// <summary>采集设备显示名，仅用于界面回显与设备失效时的兜底匹配。</summary>
    public string MicrophoneDeviceName { get; set; } = "";

    /// <summary>输入增益倍数。</summary>
    public double InputGain { get; set; } = 1.0;

    /// <summary>当前用于检测的老师档案文件名（不含扩展名）。</summary>
    public string TargetTeacherId { get; set; } = "";

    /// <summary>是否按当节课的科目自动切换目标老师。</summary>
    public bool AutoSelectTeacherBySubject { get; set; } = true;

    /// <summary>归一化分数阈值 z。</summary>
    public double ZThreshold { get; set; } = 3.5;

    /// <summary>
    /// 背景集尚不足以做 AS-norm 归一化时使用的原始余弦阈值。
    /// 余弦量纲为 0~1，不能与 <see cref="ZThreshold"/> 混用。
    /// </summary>
    public double RawThreshold { get; set; } = 0.6;

    /// <summary>判定块长度（秒）。</summary>
    public double BlockSeconds { get; set; } = 10;

    /// <summary>需要连续多少个块同时超阈值，才算“仍在说话”。</summary>
    public int MinConsecutiveBlocks { get; set; } = 2;

    /// <summary>拖堂达到该秒数时发送提醒。</summary>
    public double RemindAfterSeconds { get; set; } = 300;

    /// <summary>未成功匹配录音后继续运行的时长（秒），超过即判定拖堂结束。</summary>
    public double HangoverSeconds { get; set; } = 60;

    /// <summary>小于该秒数的拖堂不记录（秒）。</summary>
    public double MinDragSeconds { get; set; } = 30;

    /// <summary>AS-norm 背景集最少需要多少条嵌入才启用归一化。</summary>
    public int BackgroundMinCount { get; set; } = 500;

    /// <summary>背景集容量上限。</summary>
    public int BackgroundCapacity { get; set; } = 8000;

    /// <summary>是否启用桌面小组件。</summary>
    public bool EnableWidget { get; set; }

    /// <summary>小组件窗口位置 X（-1 表示自动放在屏幕右侧）。</summary>
    public double WidgetX { get; set; } = -1;

    /// <summary>小组件窗口位置 Y（-1 表示自动放在屏幕上部）。</summary>
    public double WidgetY { get; set; } = -1;

    public DragDetectorSettings Clone() => (DragDetectorSettings)MemberwiseClone();
}

