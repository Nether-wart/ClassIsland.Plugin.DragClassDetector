using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ClassIsland.Core.Abstractions.Controls;
using ClassIsland.Core.Attributes;
using ClassIsland.Plugin.DragClassDetector.Audio;
using ClassIsland.Plugin.DragClassDetector.Settings;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace ClassIsland.Plugin.DragClassDetector.Views;

/// <summary>拖堂检测设置页：采集设备选择、判定参数、目标老师档案。</summary>
[SettingsPageInfo("classisland.dragclass.settings", "拖堂检测")]
public partial class DragDetectorSettingsPage : SettingsPageBase
{

    public DragDetectorSettingsPage()
    {
        InitializeComponent();

        PluginState.EnsureFolders();
        LoadSettingsToUi();
        RefreshDevices();
        RefreshTeachers();
        RefreshProfiles();
        UpdateModelsText();
    }

    private void LoadSettingsToUi()
    {
        var s = SettingsStore.Current;
        EnableCheckBox.IsChecked = s.IsEnabled;
        GainInput.Value = (decimal)s.InputGain;
        ThresholdInput.Value = (decimal)s.ZThreshold;
        BlockInput.Value = (decimal)s.BlockSeconds;
        ConsecutiveInput.Value = (decimal)s.MinConsecutiveBlocks;
        HangoverInput.Value = (decimal)s.HangoverSeconds;
        MinDragInput.Value = (decimal)s.MinDragSeconds;
        RemindInput.Value = (decimal)s.RemindAfterSeconds;
        AutoSelectCheckBox.IsChecked = s.AutoSelectTeacherBySubject;
        WidgetCheckBox.IsChecked = s.EnableWidget;
    }

    private void UpdateModelsText()
    {
        ModelsText.Text =
            $"当前使用：{PluginState.ModelSourceText}\n" +
            $"模型目录：{PluginState.ResolvedModelsFolder}\n" +
            $"{(File.Exists(PluginState.VadModelPath) ? "✓" : "✗")} {PluginState.VadModelFileName}\n" +
            $"{(File.Exists(PluginState.SpeakerModelPath) ? "✓" : "✗")} {PluginState.SpeakerModelFileName}" +
            (PluginState.ModelsAvailable
                ? $"\n如需替换模型，把同名文件放到 {PluginState.ModelsFolder} 即可覆盖内置模型。"
                : $"\n模型缺失。内置目录：{PluginState.BundledModelsFolder}；覆盖目录：{PluginState.ModelsFolder}");
    }

    private void RefreshDevices()
    {
        var settings = SettingsStore.Current;
        var devices = AudioDevices.Enumerate();
        MicrophoneComboBox.ItemsSource = devices;

        var selected = devices.FirstOrDefault(d =>
            !string.IsNullOrWhiteSpace(settings.MicrophoneDeviceId) &&
            string.Equals(d.Id, settings.MicrophoneDeviceId, StringComparison.OrdinalIgnoreCase));

        selected ??= devices.FirstOrDefault(d =>
            !string.IsNullOrWhiteSpace(settings.MicrophoneDeviceName) &&
            string.Equals(d.Name, settings.MicrophoneDeviceName, StringComparison.Ordinal));

        // 没有任何已保存的选择时，预选系统默认录音设备，避免下拉框空白
        selected ??= devices.FirstOrDefault(d =>
            string.Equals(d.Name, AudioDevices.GetDefaultDeviceName(), StringComparison.Ordinal));
        MicrophoneComboBox.SelectedItem = selected;

        var defaultName = AudioDevices.GetDefaultDeviceName();
        MicStatusText.Text = devices.Count == 0
            ? "未找到录音设备。请检查设备是否连接，以及 Windows 设置中是否允许应用访问麦克风。"
            : $"共 {devices.Count} 个录音设备。系统默认：{(string.IsNullOrEmpty(defaultName) ? "无" : defaultName)}" +
              (selected == null ? "（未选择时使用系统默认设备）" : "");
    }

    private void RefreshTeachers()
    {
        var settings = SettingsStore.Current;
        var names = new List<string>();
        try
        {
            if (Directory.Exists(PluginState.ProfilesFolder))
            {
                names.AddRange(Directory.EnumerateFiles(PluginState.ProfilesFolder, "*.json")
                    .Select(Path.GetFileNameWithoutExtension)
                    .Where(x => !string.IsNullOrWhiteSpace(x))!);
            }
        }
        catch
        {
            // 目录不可读时保持空列表
        }

        TeacherComboBox.ItemsSource = names;
        TeacherComboBox.SelectedItem = names.FirstOrDefault(n =>
            string.Equals(n, settings.TargetTeacherId, StringComparison.OrdinalIgnoreCase));
        if (TeacherComboBox.SelectedItem == null && names.Count == 0)
            MicStatusText.Text += "\n尚未建立任何老师档案。";
    }

    private void RefreshDevicesButton_OnClick(object? sender, RoutedEventArgs e) => RefreshDevices();

    private async void TestMicButton_OnClick(object? sender, RoutedEventArgs e)
    {
        TestMicButton.IsEnabled = false;
        MicStatusText.Text = "正在采集 5 秒…";

        var device = MicrophoneComboBox.SelectedItem as AudioDeviceInfo;
        double sumSquares = 0;
        long count = 0;
        var peak = 0f;

        try
        {
            await Task.Run(() =>
            {
                using var source = new WasapiAudioSource(device?.Id, 1.0);
                source.SamplesAvailable += samples =>
                {
                    foreach (var v in samples)
                    {
                        sumSquares += (double)v * v;
                        var a = Math.Abs(v);
                        if (a > peak) peak = a;
                        count++;
                    }
                };
                var failed = (Exception?)null;
                source.Failed += ex => failed = ex;
                source.Start();

                var sw = Stopwatch.StartNew();
                while (sw.Elapsed < TimeSpan.FromSeconds(5))
                {
                    if (failed != null) throw failed;
                    Thread.Sleep(100);
                }

                if (failed != null) throw failed;
            });

            if (count == 0)
            {
                MicStatusText.Text = "采集到 0 个样本：设备没有输出音频，或系统阻止了麦克风访问。";
            }
            else
            {
                var rms = Math.Sqrt(sumSquares / count);
                var db = 20 * Math.Log10(Math.Max(rms, 1e-9));
                var peakDb = 20 * Math.Log10(Math.Max(peak, 1e-9));
                MicStatusText.Text = $"采集正常：{count / 16000.0:F1} 秒音频，RMS {db:F1} dBFS，峰值 {peakDb:F1} dBFS。" +
                                     (db < -55 ? "电平偏低，请检查麦克风摆放或提高系统输入音量。" : "");
            }
        }
        catch (Exception ex)
        {
            MicStatusText.Text = $"采集失败：{ex.Message}";
        }
        finally
        {
            TestMicButton.IsEnabled = true;
        }
    }

    private void SaveButton_OnClick(object? sender, RoutedEventArgs e)
    {
        var settings = SettingsStore.Current;
        var device = MicrophoneComboBox.SelectedItem as AudioDeviceInfo;

        settings.IsEnabled = EnableCheckBox.IsChecked == true;
        settings.MicrophoneDeviceId = device?.Id ?? "";
        settings.MicrophoneDeviceName = device?.Name ?? "";
        settings.InputGain = (double)(GainInput.Value ?? 1m);
        settings.ZThreshold = (double)(ThresholdInput.Value ?? 3.5m);
        settings.BlockSeconds = (double)(BlockInput.Value ?? 10m);
        settings.MinConsecutiveBlocks = (int)(ConsecutiveInput.Value ?? 2m);
        settings.HangoverSeconds = (double)(HangoverInput.Value ?? 120m);
        settings.MinDragSeconds = (double)(MinDragInput.Value ?? 30m);
        settings.RemindAfterSeconds = (double)(RemindInput.Value ?? 300m);
        settings.AutoSelectTeacherBySubject = AutoSelectCheckBox.IsChecked == true;
        settings.EnableWidget = WidgetCheckBox.IsChecked == true;
        settings.TargetTeacherId = TeacherComboBox.SelectedItem as string ?? "";

        SettingsStore.Save();

        SaveStatusText.Text = "已保存";
        DispatcherTimer.RunOnce(() => SaveStatusText.Text = "", TimeSpan.FromSeconds(3));
    }

    // ------------------------------------------------------------ 声纹注册

    private static string VadModelPath => PluginState.VadModelPath;

    private static string SpeakerModelPath => PluginState.SpeakerModelPath;

    /// <summary>线程安全地更新状态文本（后台流程回调可能来自线程池）。</summary>
    private void SetStatus(string text)
    {
        if (Avalonia.Threading.Dispatcher.UIThread.CheckAccess()) RecordStatusText.Text = text;
        else Avalonia.Threading.Dispatcher.UIThread.Post(() => RecordStatusText.Text = text);
    }

    private bool EnsureModels()
    {
        if (PluginState.ModelsAvailable) return true;
        RecordStatusText.Text = $"模型缺失（VAD 与说话人模型都需要）。请检查插件目录下的 models/，或把 onnx 文件放到 {PluginState.ModelsFolder}";
        UpdateModelsText();
        return false;
    }

    private async void RecordButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (!EnsureModels()) return;

        var name = TeacherNameBox.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(name))
        {
            RecordStatusText.Text = "请先填写老师姓名。";
            return;
        }

        RecordButton.IsEnabled = false;
        ImportWavButton.IsEnabled = false;

        try
        {
            // UI 值先在 UI 线程取出，再把录制与特征提取整体放到后台，避免界面卡死
            var deviceId = (MicrophoneComboBox.SelectedItem as AudioDeviceInfo)?.Id;
            var gain = (double)(GainInput.Value ?? 1m);
            var subject = TeacherSubjectBox.Text ?? "";
            var vadModelPath = VadModelPath;
            var speakerModelPath = SpeakerModelPath;
            var service = new Recognition.EnrollmentService();
            var progress = new Progress<string>(SetStatus);
            var profile = await Task.Run(() => service.RecordAndEnrollAsync(
                deviceId, gain, name, subject, vadModelPath, speakerModelPath, 90, 15, 4, progress));

            SaveProfile(profile);
        }
        catch (Exception ex)
        {
            LogError("录制声纹", ex);
            RecordStatusText.Text = $"注册失败：{ex.Message}";
        }
        finally
        {
            RecordButton.IsEnabled = true;
            ImportWavButton.IsEnabled = true;
        }
    }

    private async void ImportWavButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (!EnsureModels()) return;

        var name = TeacherNameBox.Text?.Trim() ?? "";
        if (string.IsNullOrWhiteSpace(name))
        {
            RecordStatusText.Text = "请先填写老师姓名。";
            return;
        }

        try
        {
            var top = TopLevel.GetTopLevel(this);
            if (top?.StorageProvider == null)
            {
                RecordStatusText.Text = "当前环境不支持文件选择。";
                return;
            }

            var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "选择老师讲课音频（可多选，会合并使用）",
                AllowMultiple = true,
                FileTypeFilter =
                [
                    new FilePickerFileType("音频文件")
                    {
                        Patterns = AudioFileLoader.SupportedExtensions.Select(e => "*" + e).ToArray(),
                    },
                ],
            });

            var paths = files
                .Select(f => f.TryGetLocalPath())
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => p!)
                .ToList();

            if (paths.Count == 0)
            {
                RecordStatusText.Text = "未选择文件。";
                return;
            }

            var samples = await Task.Run(() => LoadAndMerge(paths, SetStatus));

            if (samples.Length < 16000 * 20)
            {
                RecordStatusText.Text = "音频太短（至少需要 20 秒有效语音）。";
                return;
            }

            // 注意：UI 控件的属性只能在 UI 线程读取，必须在进入后台线程前取出来
            var subject = TeacherSubjectBox.Text ?? "";
            var vadModelPath = VadModelPath;
            var speakerModelPath = SpeakerModelPath;
            var service = new Recognition.EnrollmentService();
            var progress = new Progress<string>(SetStatus);
            var profile = await Task.Run(() => service.EnrollFromSamples(
                samples, name, subject, vadModelPath, speakerModelPath, 15, 4, progress));

            SaveProfile(profile);
        }
        catch (Exception ex)
        {
            LogError("导入声纹", ex);
            RecordStatusText.Text = $"导入失败：{ex.Message}";
        }
    }

    /// <summary>依次解码多个音频文件并拼接；opus 走进程内解码。</summary>
    private static float[] LoadAndMerge(IReadOnlyList<string> paths, Action<string> report)
    {
        if (paths.Count == 1)
        {
            report($"正在解码 {Path.GetFileName(paths[0])}…");
            return AudioFileLoader.LoadMono16k(paths[0]);
        }

        var merged = new List<float>();
        for (var i = 0; i < paths.Count; i++)
        {
            report($"正在解码 {i + 1}/{paths.Count}：{Path.GetFileName(paths[i])}…");
            var part = AudioFileLoader.LoadMono16k(paths[i]);
            merged.AddRange(part);
            // 每段之间补 0.5 秒静音，避免把两段语音粘成同一句
            merged.AddRange(new float[AudioFileLoader.TargetSampleRate / 2]);
            if (merged.Count > AudioFileLoader.TargetSampleRate * 1800) break; // 最多 30 分钟素材
        }
        return merged.ToArray();
    }

    /// <summary>把完整异常写进应用 stderr，便于排查录制/导入流程中的问题。</summary>
    private static void LogError(string context, Exception ex)
    {
        try
        {
            Console.Error.WriteLine($"[拖堂检测] {context} 失败：{ex}");
        }
        catch
        {
            // 忽略日志本身的问题
        }
    }

    private bool _deleteConfirmPending;
    private string _deleteConfirmId = "";

    private void SaveProfile(Recognition.TeacherProfile profile)
    {
        PluginState.EnsureFolders();
        var id = Recognition.TeacherProfileStore.BuildProfileId(profile.Name, profile.Subject);

        profile.Id = id;
        profile.Save(Path.Combine(PluginState.ProfilesFolder, id + ".json"));

        // 刚注册/导入的档案直接设为当前目标，避免多份档案时回退到排序首个（可能不是这位老师）
        var settings = SettingsStore.Current;
        if (!string.Equals(settings.TargetTeacherId, id, StringComparison.OrdinalIgnoreCase))
        {
            settings.TargetTeacherId = id;
            SettingsStore.Save();
        }

        var quality = profile.LeaveOneOutMean >= 0.6 ? "良好" : profile.LeaveOneOutMean >= 0.5 ? "一般" : "偏低（建议重录）";
        RecordStatusText.Text = $"已保存声纹：{profile.Name}（{profile.ClipCount} 段，留一相似度 {profile.LeaveOneOutMean:F3}，质量{quality}）";
        RefreshProfiles(id);
        RefreshTeachers();
    }

    private void ReloadProfilesButton_OnClick(object? sender, RoutedEventArgs e)
    {
        RefreshProfiles();
        RefreshTeachers();
    }

    /// <summary>档案列表项。</summary>
    private sealed class ProfileEntry(Recognition.TeacherProfile profile)
    {
        public string Id { get; } = profile.Id;

        public string Name { get; } = profile.Name;

        public string Subject { get; } = profile.Subject;

        public override string ToString() =>
            $"{Name}{(string.IsNullOrWhiteSpace(Subject) ? "" : $"（{Subject}）")} · {profile.ClipCount} 段 · 留一 {profile.LeaveOneOutMean:F3}";
    }

    private void RefreshProfiles(string? selectId = null)
    {
        try
        {
            var profiles = Recognition.TeacherProfileStore.List();
            var previous = selectId ?? (ProfileListBox.SelectedItem as ProfileEntry)?.Id;

            var entries = profiles.Select(p => new ProfileEntry(p)).ToList();
            ProfileListBox.ItemsSource = entries;

            if (entries.Count == 0)
            {
                RecordStatusText.Text = "尚未建立任何声纹档案。";
                return;
            }

            var target = entries.FirstOrDefault(e => string.Equals(e.Id, previous, StringComparison.OrdinalIgnoreCase))
                         ?? entries.FirstOrDefault(e => string.Equals(e.Id, SettingsStore.Current.TargetTeacherId, StringComparison.OrdinalIgnoreCase));
            ProfileListBox.SelectedItem = target;
        }
        catch (Exception ex)
        {
            RecordStatusText.Text = $"读取档案失败：{ex.Message}";
        }
    }

    private void ProfileListBox_OnSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (ProfileListBox.SelectedItem is not ProfileEntry entry) return;

        // 选中档案时把姓名/学科同步到输入框，重命名直接用这两个值
        TeacherNameBox.Text = entry.Name;
        TeacherSubjectBox.Text = entry.Subject;
    }

    private void RenameProfileButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ProfileListBox.SelectedItem is not ProfileEntry entry)
        {
            RecordStatusText.Text = "请先在列表中选中要重命名的档案。";
            return;
        }

        var newName = TeacherNameBox.Text?.Trim() ?? "";
        var newSubject = TeacherSubjectBox.Text?.Trim() ?? "";

        if (!Recognition.TeacherProfileStore.Rename(entry.Id, newName, newSubject, out var newId, out var error))
        {
            RecordStatusText.Text = $"重命名失败：{error}";
            return;
        }

        // 设置里若指向旧档案，改为新 ID
        var settings = SettingsStore.Current;
        if (string.Equals(settings.TargetTeacherId, entry.Id, StringComparison.OrdinalIgnoreCase))
        {
            settings.TargetTeacherId = newId;
            SettingsStore.Save();
        }

        // 先同步检测服务的内存状态（背景集缓存、进行中的会话），再同步历史记录；
        // 两者分开处理，避免数据库写入失败时会话仍持有旧 ID，把数据写回旧名下
        try
        {
            ClassIsland.Shared.IAppHost.TryGetService<Host.DragMonitorService>()?
                .HandleProfileRenamed(entry.Id, newId, newName, newSubject);
        }
        catch
        {
            // 同步失败不影响重命名本身
        }

        try
        {
            ClassIsland.Shared.IAppHost.TryGetService<Storage.DragDatabase>()?
                .RenameTeacher(entry.Id, newId, newName);
        }
        catch
        {
            // 同步失败不影响重命名本身
        }

        RecordStatusText.Text = $"已重命名：{entry.Name} → {newName}" +
                                (string.Equals(newName, entry.Name, StringComparison.Ordinal) ? "（仅修改学科）" : "");
        RefreshProfiles(newId);
        RefreshTeachers();
    }

    private void DeleteProfileButton_OnClick(object? sender, RoutedEventArgs e)
    {
        if (ProfileListBox.SelectedItem is not ProfileEntry entry)
        {
            RecordStatusText.Text = "请先在列表中选中要移除的档案。";
            return;
        }

        // 两段式确认，避免误删
        if (!_deleteConfirmPending || !string.Equals(_deleteConfirmId, entry.Id, StringComparison.Ordinal))
        {
            _deleteConfirmPending = true;
            _deleteConfirmId = entry.Id;
            DeleteProfileButton.Content = $"再次点击确认移除「{entry.Name}」";
            DispatcherTimer.RunOnce(() =>
            {
                _deleteConfirmPending = false;
                _deleteConfirmId = "";
                DeleteProfileButton.Content = "移除档案";
            }, TimeSpan.FromSeconds(6));
            RecordStatusText.Text = "移除档案会删除该老师的声纹数据，且不可恢复。";
            return;
        }

        _deleteConfirmPending = false;
        _deleteConfirmId = "";
        DeleteProfileButton.Content = "移除档案";

        if (!Recognition.TeacherProfileStore.Delete(entry.Id, out var error))
        {
            RecordStatusText.Text = $"移除失败：{error}";
            return;
        }

        var settings = SettingsStore.Current;
        if (string.Equals(settings.TargetTeacherId, entry.Id, StringComparison.OrdinalIgnoreCase))
        {
            settings.TargetTeacherId = "";
            SettingsStore.Save();
        }

        // 清理检测服务里的背景集缓存；若正在用该档案检测，会先结束会话并阻止背景集回写
        try
        {
            ClassIsland.Shared.IAppHost.TryGetService<Host.DragMonitorService>()?
                .HandleProfileDeleted(entry.Id);
        }
        catch
        {
            // 清理失败不影响档案删除
        }

        RecordStatusText.Text = $"已移除档案：{entry.Name}";
        RefreshProfiles();
        RefreshTeachers();
    }

    // -------------------------------------------------------------- 模型

    private void PreviewWidgetButton_OnClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            var settings = SettingsStore.Current;
            if (!settings.EnableWidget)
            {
                settings.EnableWidget = true;
                WidgetCheckBox.IsChecked = true;
                SettingsStore.Save();
            }

            var monitor = ClassIsland.Shared.IAppHost.TryGetService<Host.DragMonitorService>();
            monitor?.StartWidgetPreview();
            SaveStatusText.Text = "已进入小组件预览（不会写入数据）";
        }
        catch (Exception ex)
        {
            SaveStatusText.Text = $"预览失败：{ex.Message}";
        }
    }

    private void OpenModelsButton_OnClick(object? sender, RoutedEventArgs e)
    {
        try
        {
            PluginState.EnsureFolders();
            Process.Start(new ProcessStartInfo
            {
                FileName = "explorer.exe",
                Arguments = $"\"{PluginState.ResolvedModelsFolder}\"",
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            RecordStatusText.Text = $"打开目录失败：{ex.Message}";
        }
    }

    private void CheckModelsButton_OnClick(object? sender, RoutedEventArgs e) => UpdateModelsText();
}












