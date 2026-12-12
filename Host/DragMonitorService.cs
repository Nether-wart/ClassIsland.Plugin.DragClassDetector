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

    /// <summary>按老师档案分开的 AS-norm 背景集：各自只累积「非本人」的语音，
    /// 避免上一位老师的声音污染当前老师的背景集。</summary>
    private readonly Dictionary<string, BackgroundModel> _backgrounds = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _sync = new();

    private IAudioSource? _audio;
    private RecognitionEngine? _engine;
    private DragSessionDetector? _detector;
    private Timer? _timer;
    private TeacherProfile? _profile;
    private BackgroundModel _background = new();
    private string _backgroundId = "";
    private string _subjectName = "";
    private bool _reminded;
    private double _liveDragSeconds;
    private bool _feedbackSubmitted;
    private long? _lastRecordId;
    private string _lastTeacherId = "";
    private string _lastTeacherName = "";
    private string _lastSubjectName = "";
    private double? _previewSeconds;

    public DragMonitorService(ILessonsService lessons, ILogger<DragMonitorService> logger, DragDatabase database)
    {
        _lessons = lessons;
        _logger = logger;
        _database = database;
    }

    /// <summary>AS-norm 背景集当前条数（未开始会话时返回各档案背景集之和）。</summary>
    public int BackgroundCount
    {
        get
        {
            // UI 线程会读，检测线程/宿主事件会写 _backgrounds，必须与 GetBackground 用同一把锁
            lock (_sync)
            {
                return _backgroundId.Length > 0
                    ? _background.Count
                    : _backgrounds.Values.Sum(m => m.Count);
            }
        }
    }

    /// <summary>
    /// 检测当前实际是否启用归一化。背景集缓存保留的是加载时的最少条数，
    /// 运行中修改设置后可能与 SettingsStore 里的值不同，因此不能拿当前设置直接判断。
    /// </summary>
    public bool IsBackgroundReady
    {
        get
        {
            lock (_sync)
            {
                return _backgroundId.Length > 0 ? _background.IsReady : BackgroundCount > 0;
            }
        }
    }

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
        {
            // 新一节刚开始、还没有任何匹配时不要沿用上一节的数字，也不让用户在这种情况下反馈
            if (_liveDragSeconds <= 0) return DragWidgetState.Empty;
            return new DragWidgetState(true, Math.Max(0, _liveDragSeconds), true,
                _profile?.Name ?? "", _subjectName, _detector.BellTime);
        }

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
                            TeacherId = _lastTeacherId,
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

    /// <summary>
    /// 档案重命名后同步内存状态：背景集缓存改用新 ID 作为键；若正在用该档案检测，
    /// 连同会话的目标老师一起更新，否则结束时会按旧 ID 把背景集写回已改名的文件。
    /// </summary>
    public void HandleProfileRenamed(string oldId, string newId, string newName, string newSubject)
    {
        if (string.IsNullOrWhiteSpace(oldId) || string.IsNullOrWhiteSpace(newId)) return;

        lock (_sync)
        {
            if (!string.Equals(oldId, newId, StringComparison.Ordinal)
                && _backgrounds.Remove(oldId, out var model))
                _backgrounds[newId] = model;

            if (!string.Equals(_backgroundId, oldId, StringComparison.OrdinalIgnoreCase)) return;

            _backgroundId = newId;
            if (_profile != null)
            {
                _profile.Id = newId;
                _profile.Name = newName;
                _profile.Subject = newSubject;
            }
            _lastTeacherId = newId;
            _lastTeacherName = newName;

            // 改名瞬间可能正好有会话结束、按旧路径把背景集写了回去：在锁内再迁移一次兜底
            TeacherProfileStore.MigrateBackground(oldId, newId);
            RaiseWidgetState();
        }
    }

    /// <summary>
    /// 档案删除后清理背景集缓存。若该档案正在检测，先清掉 _backgroundId 再结束会话，
    /// 避免结束流程把背景集重新写回刚被删除的文件。
    /// </summary>
    public void HandleProfileDeleted(string teacherId)
    {
        if (string.IsNullOrWhiteSpace(teacherId)) return;

        lock (_sync)
        {
            _backgrounds.Remove(teacherId);

            if (!string.Equals(_backgroundId, teacherId, StringComparison.OrdinalIgnoreCase)) return;

            _backgroundId = "";
            EndSessionInternal("档案已删除");

            // 若档案删除与会话结束并发，结束流程可能已把背景集写回；锁内再清理一次
            TeacherProfileStore.DeleteBackground(teacherId);
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        PluginState.EnsureFolders();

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

        _logger.LogInformation("[拖堂检测] 服务已启动，背景集 {Count} 条（{Profiles} 个档案）",
            BackgroundCount, _backgrounds.Count);

        // 验证模式：不等真实课表，启动即用测试音频跑一节
        if (Environment.GetEnvironmentVariable("DRAGCLASS_TEST_AUDIO_FILE") is { Length: > 0 } testFile)
        {
            _logger.LogInformation("[拖堂检测] 测试模式：以 {File} 作为麦克风输入", testFile);
            StartSession(SettingsStore.Current);
        }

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

    /// <summary>
    /// 取某位老师的背景集：首次访问时从磁盘加载。没有专属文件时退用旧版的全局背景集做种子，
    /// 避免升级后已累积的上千条嵌入丢失、精度暂时回退。
    /// </summary>
    /// <remarks>只在会话开始时（持有 _sync）调用，加载按档案惰性进行，避免启动时把所有档案的
    /// 背景集（每份约 6MB）一次性读进内存。</remarks>
    private BackgroundModel GetBackground(string teacherId)
    {
        if (_backgrounds.TryGetValue(teacherId, out var model)) return model;

        var settings = SettingsStore.Current;
        model = new BackgroundModel(settings.BackgroundCapacity, settings.BackgroundMinCount);
        var path = PluginState.BackgroundPath(teacherId);
        if (File.Exists(path))
        {
            model.Load(path);
        }
        else if (File.Exists(PluginState.LegacyBackgroundPath))
        {
            // 旧版全局集可能含其他老师的声音，只当冷启动种子；新样本只进各自档案集，会逐渐稀释
            model.Load(PluginState.LegacyBackgroundPath);
        }

        _backgrounds[teacherId] = model;
        return model;
    }

    /// <summary>
    /// 选择音频输入源。设置了 <c>DRAGCLASS_TEST_AUDIO_FILE</c> 时改用文件回放，
    /// 用于在没有可控麦克风输入的环境里验证完整检测流程；正式运行仍然是 WASAPI 采集。
    /// </summary>
    private IAudioSource CreateAudioSource(DragDetectorSettings settings)
    {
        if (Environment.GetEnvironmentVariable("DRAGCLASS_TEST_AUDIO_FILE") is { Length: > 0 } path)
        {
            var replay = new ReplayAudioSource(path, settings.InputGain);
            replay.Completed += () => EndSessionInternal("测试音频结束");
            return replay;
        }

        return new WasapiAudioSource(settings.MicrophoneDeviceId, settings.InputGain);
    }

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
                _lastTeacherId = profile.Id;
                _lastTeacherName = profile.Name;
                _lastSubjectName = _subjectName;
                _background = GetBackground(profile.Id);
                _backgroundId = profile.Id;
                _engine = new RecognitionEngine(vad, sv, profile, _background,
                    zThreshold: settings.ZThreshold, rawThreshold: settings.RawThreshold);
                _engine.WindowScored += OnWindowScored;

                _detector = new DragSessionDetector(settings.BlockSeconds, settings.ZThreshold,
                    settings.MinConsecutiveBlocks, settings.RawThreshold);
                _detector.StartSession(DateTime.Now, 0);

                _audio = CreateAudioSource(settings);
                _audio.SamplesAvailable += OnSamplesAvailable;
                _audio.Failed += ex => _logger.LogError(ex, "[拖堂检测] 采集失败");
                _audio.Start();

                _logger.LogInformation("[拖堂检测] 开始检测，目标老师 {Name}，设备 {Device}", profile.Name, _audio.DeviceName);
                // 立刻清掉上一节的展示，避免课间前 20 秒挂着急上一节的数字让用户误反馈
                RaiseWidgetState();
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
        _detector?.OnWindow(score);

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
        // 宿主事件、定时器和用户反馈可能来自不同线程，结束流程必须串行化：
        // 重复 StopSession / 两个线程同时写同一个 background 临时文件都会出问题。
        // lock 可重入，StartSession / OnTimer / SubmitFeedback 已经持锁调用时不会自锁。
        lock (_sync)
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
                    if (_backgroundId.Length > 0) _background.Save(PluginState.BackgroundPath(_backgroundId));
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[拖堂检测] 保存背景集失败");
                }
                _logger.LogInformation("[拖堂检测] 会话结束：{Reason}", reason);
                RaiseWidgetState();
            }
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
            var teacherId = _profile?.Id ?? _lastTeacherId;
            var teacherName = _profile?.Name ?? _lastTeacherName;
            _lastTeacherId = teacherId;

            _lastRecordId = _database.Insert(new DragRecord
            {
                BellTime = result.BellTime,
                LastMatchTime = result.LastMatchTime,
                DragSeconds = result.DragSeconds,
                SubjectName = _subjectName,
                TeacherId = teacherId,
                TeacherName = teacherName,
                PeakZ = result.PeakZ,
            });
            _logger.LogInformation("[拖堂检测] 已记录拖堂 {Drag:F0}s（{Subject} {Teacher}）",
                result.DragSeconds, _subjectName, teacherName);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[拖堂检测] 写入数据库失败");
        }
    }

    private TeacherProfile? ResolveProfile(DragDetectorSettings settings)
    {
        var profiles = TeacherProfileStore.List();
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

        var configured = profiles.FirstOrDefault(p =>
            string.Equals(p.Id, settings.TargetTeacherId, StringComparison.OrdinalIgnoreCase));
        if (configured != null) return configured;

        // 静默回退到排序首个档案会让人误以为认的是目标老师，至少留下痕迹便于排查
        _logger.LogWarning("[拖堂检测] 目标老师档案「{Id}」不存在或未设置，回退到「{Fallback}」",
            settings.TargetTeacherId, profiles[0].Id);
        return profiles[0];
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






