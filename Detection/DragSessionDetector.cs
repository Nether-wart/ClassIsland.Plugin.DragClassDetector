using ClassIsland.Plugin.DragClassDetector.Recognition;

namespace ClassIsland.Plugin.DragClassDetector.Detection;

/// <summary>一次拖堂会话的结果。</summary>
public sealed class DragSessionResult
{
    public DateTime BellTime { get; init; }

    /// <summary>老师最后说话的绝对时刻。为 null 表示整段课间都没有匹配到目标老师。</summary>
    public DateTime? LastMatchTime { get; init; }

    /// <summary>拖堂秒数。</summary>
    public double DragSeconds { get; init; }

    /// <summary>本次会话中 z 的最高值。</summary>
    public double PeakZ { get; init; }

    /// <summary>是否达到记录门槛。</summary>
    public bool IsRecorded => DragSeconds > 0;
}

/// <summary>
/// 拖堂判定状态机。
/// </summary>
/// <remarks>
/// 规则来自真实录音校准：
/// 1) 以 10 秒为块，块内所有窗口归一化分数的均值 ≥ 阈值（默认 3.5）视为该块"老师在场"；
/// 2) 需要连续 N 块（默认 2，即至少 20 秒持续）才认定"仍在拖堂"，抑制孤立噪点；
/// 3) 拖堂结束时刻取最后一个达标块内、最后一个达阈窗口的时刻，保留 0.5 秒分辨率。
///
/// 对比：若直接用"最后一个达阈窗口"，在老师中途停讲的录音上会把结束时刻高估 60~80 秒。
/// </remarks>
public sealed class DragSessionDetector(double blockSeconds, double zThreshold, int minConsecutiveBlocks)
{
    private readonly List<(double Time, double Score, bool Hit)> _blockWindows = [];
    private readonly List<(double Start, double End, double Mean)> _recentBlocks = [];

    private double _bellTime;
    private double _currentBlockIndex = double.NaN;
    private bool _active;

    public double BlockSeconds { get; } = Math.Max(1, blockSeconds);

    public double ZThreshold { get; } = zThreshold;

    public int MinConsecutiveBlocks { get; } = Math.Max(1, minConsecutiveBlocks);

    /// <summary>是否处于一次拖堂会话中。</summary>
    public bool IsActive => _active;

    /// <summary>老师最后被确认说话的绝对时刻（基于窗口时间轴）。</summary>
    public DateTime? LastMatchTime { get; private set; }

    /// <summary>本次会话的峰值 z。</summary>
    public double PeakZ { get; private set; }

    /// <summary>会话开始（下课铃响）。</summary>
    public void StartSession(DateTime bellTime, double audioTimeSeconds)
    {
        _active = true;
        BellTime = bellTime;
        _bellTime = audioTimeSeconds;
        _currentBlockIndex = double.NaN;
        _blockWindows.Clear();
        _recentBlocks.Clear();
        LastMatchTime = null;
        PeakZ = double.MinValue;
    }

    public DateTime BellTime { get; private set; }

    /// <summary>停止会话并返回结果。dragSeconds 为 0 表示没有拖堂。</summary>
    public DragSessionResult StopSession()
    {
        FlushBlock();
        _active = false;
        var last = LastMatchTime;
        return new DragSessionResult
        {
            BellTime = BellTime,
            LastMatchTime = last,
            DragSeconds = last is { } t ? Math.Max(0, (t - BellTime).TotalSeconds) : 0,
            PeakZ = PeakZ == double.MinValue ? 0 : PeakZ,
        };
    }

    /// <summary>送入一个窗口得分。</summary>
    public void OnWindow(WindowScore score, double rawThreshold)
    {
        if (!_active) return;

        var value = score.HasZ ? score.Z : double.NaN;
        var hit = score.IsHit(ZThreshold, rawThreshold);
        if (double.IsNaN(value)) value = score.RawCosine;

        if (Math.Abs(value) > PeakZ) PeakZ = Math.Abs(value);

        var index = Math.Floor((score.TimeSeconds - _bellTime) / BlockSeconds);
        if (double.IsNaN(_currentBlockIndex))
        {
            _currentBlockIndex = index;
        }
        else if (index > _currentBlockIndex)
        {
            FlushBlock();
            _blockWindows.Clear();
            _currentBlockIndex = index;
        }

        _blockWindows.Add((score.TimeSeconds, value, hit));
    }

    private void FlushBlock()
    {
        if (_blockWindows.Count == 0) return;

        var start = _bellTime + _currentBlockIndex * BlockSeconds;
        var end = start + BlockSeconds;
        var mean = _blockWindows.Average(w => w.Score);
        _recentBlocks.Add((start, end, mean));

        // 只保留最近若干个块，避免无限增长
        var keep = Math.Max(MinConsecutiveBlocks + 2, 4);
        while (_recentBlocks.Count > keep) _recentBlocks.RemoveAt(0);

        if (_recentBlocks.Count < MinConsecutiveBlocks) return;

        var tail = _recentBlocks.Skip(_recentBlocks.Count - MinConsecutiveBlocks).ToList();
        if (tail.Any(b => b.Mean < ZThreshold)) return;

        // 连续达标：把结束时刻细化到最后一个达阈窗口
        var lastHit = _blockWindows.Where(w => w.Hit).Select(w => w.Time).DefaultIfEmpty(end).Max();
        var absolute = BellTime.AddSeconds(lastHit - _bellTime);
        if (LastMatchTime == null || absolute > LastMatchTime)
            LastMatchTime = absolute;
    }

    /// <summary>是否已经超过 hangover 没有匹配（用于判定拖堂结束）。</summary>
    public bool IsExpired(DateTime now, double hangoverSeconds)
    {
        var reference = LastMatchTime ?? BellTime;
        return (now - reference).TotalSeconds > hangoverSeconds;
    }
}
