using ClassIsland.Core.Abstractions.Services;
using ClassIsland.Plugin.DragClassDetector.Audio;
using ClassIsland.Plugin.DragClassDetector.Detection;
using ClassIsland.Plugin.DragClassDetector.Recognition;
using ClassIsland.Plugin.DragClassDetector.Settings;
using ClassIsland.Plugin.DragClassDetector.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ClassIsland.Plugin.DragClassDetector.Host;

/// <summary>
/// 拖堂检测主服务：下课时启动识别管线，课间持续判定，结束后落库并释放资源。
/// </summary>
public sealed class DragMonitorService : IHostedService, IDisposable
{
    private readonly ILessonsService _lessons;
    private readonly ILogger<DragMonitorService> _logger;
    private readonly DragDatabase _database;
    private readonly BackgroundModel _background = new();
    private readonly object _sync = new();

    private WasapiAudioSource? _audio;
    private RecognitionEngine? _engine;
    private DragSessionDetector? _detector;
    private Timer? _timer;
    private TeacherProfile? _profile;
    private string _subjectName = "";
    private bool _reminded;
    private double _liveDragSeconds;
    private bool _feedbackSubmitted;
    private long? _lastRecordId;
    private string _lastTeacherName = "";
    private string _lastSubjectName = "";
    private double? _previewSeconds;

    public DragMonitorService(ILessonsService lessons, ILogger<DragMonitorService> logger, DragDatabase database)
    {
        _lessons = lessons;
        _logger = logger;
        _database = database;
    }

    /// <summary>AS-norm 背景集当前条数。</summary>
    public int BackgroundCount => _background.Count;

    /// <summary>是否正在检测。</summary>
    public bool IsRunning => _detector is { IsActive: true };

    /// <summary>最近一次窗口得分，供设置页实时显示。</summary>
    public WindowScore? LastScore => _engine?.LastScore;

    /// <summary>最近一次会话结果。</summary>
    public DragSessionResult? LastResult { get; private set; }

    /// <summary>小组件需要的数据发生变化时触发。</summary>
    public event EventHandler? WidgetStateChanged;

    /// <summary>当前小组件状态快照。</summary>
    public DragWidgetState WidgetState => BuildWidgetState();

    private void RaiseWidgetState() => WidgetStateChanged?.Invoke(this, EventArgs.Empty);

    /// <summary>是否处于小组件预览模式（不写数据库、不写反馈）。</summary>
    public bool IsWidgetPreview => _previewSeconds.HasValue;

    /// <summary>进入小组件预览模式，用一个假数据展示交互流程。</summary>
    public void StartWidgetPreview(double seconds = 137)
    {
        lock (_sync)
        {
            _previewSeconds = seconds;
            _feedbackSubmitted = false;
            RaiseWidgetState();
        }
    }

    private DragWidgetState BuildWidgetState()
    {
        if (_previewSeconds is { } preview)
            return _feedbackSubmitted
                ? DragWidgetState.Empty
                : new DragWidgetState(true, preview, true, "预览老师", "预览科目", DateTime.Now);

        if (_feedbackSubmitted) return DragWidgetState.Empty;

        if (_detector is { IsActive: true })
            return new DragWidgetState(true, Math.Max(0, _liveDragSeconds), true,
                _profile?.Name ?? "", _subjectName, _detector.BellTime);

        if (LastResult is { DragSeconds: > 0 } result)
            return new DragWidgetState(true, result.DragSeconds, false,
                _lastTeacherName, _lastSubjectName, result.BellTime);

        return DragWidgetState.Empty;
    }

    /// <summary>
    /// 用户对当前拖堂结果做反馈：写入反馈文件，必要时修正数据库记录，并立即停止本节检测。
    /// </summary>
    /// <param name="accurate">用户是否认可系统结果。</param>
    /// <param name="correctedSeconds">用户填写的拖堂秒数（认可时传 null）。</param>
    public void SubmitFeedback(bool accurate, double? correctedSeconds)
    {
        lock (_sync)
        {
            if (_previewSeconds != null)
            {
                // 预览模式下只演示流程，不落库
                _previewSeconds = null;
                _feedbackSubmitted = true;
                RaiseWidgetState();
                return;
            }

            var wasLive = _detector is { IsActive: true };
            var detected = wasLive ? _liveDragSeconds : LastResult?.DragSeconds ?? 0;
            var bell = _detector is { IsActive: true } ? _detector.BellTime : LastResult?.BellTime ?? DateTime.Now;

            // 反馈后立即停止本节检测
            if (wasLive) EndSessionInternal("用户反馈");

            var corrected = correctedSeconds is { } c ? Math.Max(0, c) : detected;

            try
            {
                if (correctedSeconds.HasValue)
                {
                    if (_lastRecordId is { } id)
                        _database.UpdateDragSeconds(id, corrected, bell.AddSeconds(corrected));
                    else if (corrected >= SettingsStore.Current.MinDragSeconds)
                        _lastRecordId = _database.Insert(new DragRecord
                        {
                            BellTime = bell,
                            LastMatchTime = bell.AddSeconds(corrected),
                            DragSeconds = corrected,
                            SubjectName = string.IsNullOrEmpty(_lastSubjectName) ? _subjectName : _lastSubjectName,
                            TeacherId = "",
                            TeacherName = _lastTeacherName,
                            PeakZ = LastResult?.PeakZ ?? 0,
                        });
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[拖堂检测] 修正记录失败");
            }

            try
            {
                DragFeedbackStore.Append(new DragFeedbackRecord
                {
                    BellTime = bell,
                    SubjectName = string.IsNullOrEmpty(_lastSubjectName) ? _subjectName : _lastSubjectName,
                    TeacherName = _lastTeacherName,
                    DetectedSeconds = detected,
                    Accurate = accurate,
                    CorrectedSeconds = correctedSeconds,
                    WasLive = wasLive,
                });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[拖堂检测] 写入反馈失败");
            }

            _feedbackSubmitted = true;
            _logger.LogInformation("[拖堂检测] 用户反馈：准确={Accurate}，检测 {Detected:F0}s，采纳 {Corrected:F0}s",
                accurate, detected, corrected);
            RaiseWidgetState();
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        PluginState.EnsureFolders();
        _background.Load(BackgroundModelPath);

        try
        {
            _database.Initialize();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[拖堂检测] 初始化数据库失败");
        }

        _lessons.OnBreakingTime += OnBreakingTime;
        _lessons.OnClass += OnClass;
        _timer = new Timer(OnTimer, null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));

        _logger.LogInformation("[拖堂检测] 服务已启动，背景集 {Count} 条", _background.Count);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _lessons.OnBreakingTime -= OnBreakingTime;
        _lessons.OnClass -= OnClass;
        _timer?.Dispose();
        _timer = null;
        EndSession("插件停止");
        return Task.CompletedTask;
    }

    private static string BackgroundModelPath => Path.Combine(PluginState.ConfigFolder, "background.bin");

    private void OnBreakingTime(object? sender, EventArgs e)
    {
        var settings = SettingsStore.Current;
        if (!settings.IsEnabled)
        {
            _logger.LogInformation("[拖堂检测] 未启用，跳过本节检测");
            return;
        }
        StartSession(settings);
    }

    private void OnClass(object? sender, EventArgs e) => EndSession("上课铃响");

    private void StartSession(DragDetectorSettings settings)
    {
        lock (_sync)
        {
            EndSessionInternal("重新开始");

            var vad = PluginState.VadModelPath;
            var sv = PluginState.SpeakerModelPath;
            if (!File.Exists(vad) || !File.Exists(sv))
            {
                _logger.LogWarning("[拖堂检测] 模型缺失：{Vad} / {Sv}", vad, sv);
                return;
            }

            var profile = ResolveProfile(settings);
            if (profile == null)
            {
                _logger.LogWarning("[拖堂检测] 没有可用的老师声纹档案，跳过检测");
                return;
            }

            try
            {
                _profile = profile;
                _subjectName = _lessons.CurrentSubject?.Name ?? "";
                _reminded = false;
                _liveDragSeconds = 0;
                _feedbackSubmitted = false;
                _lastRecordId = null;
                _lastTeacherName = profile.Name;
                _lastSubjectName = _subjectName;
                _engine = new RecognitionEngine(vad, sv, profile, _background);
                _engine.WindowScored += OnWindowScored;

                _detector = new DragSessionDetector(settings.BlockSeconds, settings.ZThreshold, settings.MinConsecutiveBlocks);
                _detector.StartSession(DateTime.Now, 0);

                _audio = new WasapiAudioSource(settings.MicrophoneDeviceId, settings.InputGain);
                _audio.SamplesAvailable += OnSamplesAvailable;
                _audio.Failed += ex => _logger.LogError(ex, "[拖堂检测] 采集失败");
                _audio.Start();

                _logger.LogInformation("[拖堂检测] 开始检测，目标老师 {Name}，设备 {Device}", profile.Name, _audio.DeviceName);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[拖堂检测] 启动失败");
                EndSessionInternal("启动失败");
            }
        }
    }

    private void OnSamplesAvailable(float[] samples)
    {
        try
        {
            _engine?.Push(samples);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[拖堂检测] 处理音频失败");
        }
    }

    private void OnWindowScored(WindowScore score)
    {
        var settings = SettingsStore.Current;
        _detector?.OnWindow(score, settings.ZThreshold - 2.0);

        if (_detector?.LastMatchTime is { } last)
        {
            var drag = (last - _detector.BellTime).TotalSeconds;
            if (drag > _liveDragSeconds)
            {
                _liveDragSeconds = drag;
                RaiseWidgetState();
            }

            if (!_reminded && drag >= settings.RemindAfterSeconds)
            {
                _reminded = true;
                var name = _profile?.Name ?? "任课老师";
                DragEvents.RequestNotice("检测到拖堂",
                    $"{name}老师已经拖堂 {FormatDuration(drag)}，请注意下课时间。");
                _logger.LogInformation("[拖堂检测] 已发送提醒，拖堂 {Drag:F0}s", drag);
            }
        }
    }

    private void OnTimer(object? state)
    {
        try
        {
            lock (_sync)
            {
                if (_detector is not { IsActive: true }) return;
                var settings = SettingsStore.Current;
                if (_detector.IsExpired(DateTime.Now, settings.HangoverSeconds))
                {
                    _logger.LogInformation("[拖堂检测] 超过 {Hangover}s 未匹配，判定结束", settings.HangoverSeconds);
                    EndSessionInternal("超时");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[拖堂检测] 定时检查失败");
        }
    }

    private void EndSession(string reason) => EndSessionInternal(reason);

    private void EndSessionInternal(string reason)
    {
        if (_detector == null && _audio == null && _engine == null) return;

        try
        {
            if (_audio != null)
            {
                _audio.SamplesAvailable -= OnSamplesAvailable;
                _audio.Dispose();
                _audio = null;
            }

            if (_engine != null)
            {
                _engine.WindowScored -= OnWindowScored;
                _engine.Dispose();
                _engine = null;
            }

            if (_detector is { IsActive: true })
            {
                var result = _detector.StopSession();
                LastResult = result;
                PersistResult(result);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[拖堂检测] 结束会话失败");
        }
        finally
        {
            _lastTeacherName = _profile?.Name ?? _lastTeacherName;
            _lastSubjectName = string.IsNullOrEmpty(_subjectName) ? _lastSubjectName : _subjectName;
            _detector = null;
            _profile = null;
            try
            {
                _background.Save(BackgroundModelPath);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[拖堂检测] 保存背景集失败");
            }
            _logger.LogInformation("[拖堂检测] 会话结束：{Reason}", reason);
            RaiseWidgetState();
        }
    }

    private void PersistResult(DragSessionResult result)
    {
        var settings = SettingsStore.Current;
        if (result.DragSeconds < settings.MinDragSeconds || result.LastMatchTime == null)
        {
            _logger.LogInformation("[拖堂检测] 拖堂 {Drag:F0}s 未达记录门槛，忽略", result.DragSeconds);
            return;
        }

        try
        {
            _lastRecordId = _database.Insert(new DragRecord
            {
                BellTime = result.BellTime,
                LastMatchTime = result.LastMatchTime,
                DragSeconds = result.DragSeconds,
                SubjectName = _subjectName,
                TeacherId = _profile?.Id ?? "",
                TeacherName = _profile?.Name ?? "",
                PeakZ = result.PeakZ,
            });
            _logger.LogInformation("[拖堂检测] 已记录拖堂 {Drag:F0}s（{Subject} {Teacher}）",
                result.DragSeconds, _subjectName, _profile?.Name);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[拖堂检测] 写入数据库失败");
        }
    }

    private TeacherProfile? ResolveProfile(DragDetectorSettings settings)
    {
        var folder = PluginState.ProfilesFolder;
        if (!Directory.Exists(folder)) return null;

        var profiles = new List<TeacherProfile>();
        foreach (var file in Directory.EnumerateFiles(folder, "*.json"))
        {
            var p = TeacherProfile.Load(file);
            if (p == null) continue;
            p.Id = Path.GetFileNameWithoutExtension(file);
            profiles.Add(p);
        }
        if (profiles.Count == 0) return null;

        if (settings.AutoSelectTeacherBySubject && _lessons.CurrentSubject is { } subject)
        {
            var byTeacher = profiles.FirstOrDefault(p =>
                !string.IsNullOrWhiteSpace(subject.TeacherName) &&
                string.Equals(p.Name, subject.TeacherName, StringComparison.Ordinal));
            if (byTeacher != null) return byTeacher;

            var bySubject = profiles.FirstOrDefault(p =>
                !string.IsNullOrWhiteSpace(p.Subject) &&
                string.Equals(p.Subject, subject.Name, StringComparison.Ordinal));
            if (bySubject != null) return bySubject;
        }

        return profiles.FirstOrDefault(p =>
                   string.Equals(p.Id, settings.TargetTeacherId, StringComparison.OrdinalIgnoreCase))
               ?? profiles[0];
    }

    private static string FormatDuration(double seconds)
    {
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalMinutes >= 1
            ? $"{(int)ts.TotalMinutes} 分 {ts.Seconds} 秒"
            : $"{(int)ts.TotalSeconds} 秒";
    }

    public void Dispose()
    {
        _timer?.Dispose();
        EndSessionInternal("释放");
    }
}






