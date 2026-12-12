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
/// 2) 一个完整块内还必须至少有一半的窗口有语音评估结果，否则整块视为不在场：
///    否则 10 秒里只响一两声的块也会被记成"在场"，把两段被长静音隔开的短语音桥接成连续拖堂；
/// 3) 需要连续 N 块（默认 2，即至少 20 秒持续）才认定"仍在拖堂"，抑制孤立噪点；
/// 4) 拖堂结束时刻取最后一个达标块内、最后一个达阈窗口的时刻，保留 0.5 秒分辨率。
///
/// 对比：若直接用"最后一个达阈窗口"，在老师中途停讲的录音上会把结束时刻高估 60~80 秒。
///
/// 双阈值：AS-norm 背景集不足 500 条时窗口没有 z 分数，此时分数是原始余弦（量纲 0~1），
/// 不能与 z（阈值 3.5）比较，必须走 <c>rawThreshold</c> 这条通路。
/// 两条通路按块分别统计；混在同一块里时（背景集刚好在块内就绪）任一通路达标即算达标。
/// </remarks>
public sealed class DragSessionDetector(
    double blockSeconds,
    double zThreshold,
    int minConsecutiveBlocks,
    double rawThreshold = 0.60,
    double hopSeconds = 0.5)
{
    /// <summary>一个窗口的判定结果：值为 z 或原始余弦，FromZ 标明量纲。</summary>
    private readonly record struct WindowSample(double Time, double Value, bool FromZ, bool Hit);

    /// <summary>一个已结算的判定块。</summary>
    private readonly record struct BlockStat(int Index, bool Qualified);

    private readonly List<WindowSample> _blockWindows = [];
    private readonly List<BlockStat> _recentBlocks = [];

    private double _bellTime;
    private int _currentBlockIndex;
    private bool _hasBlock;
    private bool _active;
    private double _peakZ = double.MinValue;

    public double BlockSeconds { get; } = Math.Max(1, blockSeconds);

    public double ZThreshold { get; } = zThreshold;

    /// <summary>没有 z 分数时使用的原始余弦阈值。</summary>
    public double RawThreshold { get; } = rawThreshold;

    /// <summary>窗口跳长（秒），用于估算一个完整块应有多少个窗口。</summary>
    public double HopSeconds { get; } = Math.Max(0.1, hopSeconds);

    public int MinConsecutiveBlocks { get; } = Math.Max(1, minConsecutiveBlocks);

    /// <summary>
    /// 一个完整块至少需要多少个「有语音评估结果」的窗口才算在场。
    /// 取块内窗口上限的一半：低于此值的块说明大部分时间没有讲课声，不能参与连续判定。
    /// </summary>
    private int MinimumWindowsPerBlock => Math.Max(2, (int)Math.Ceiling(BlockSeconds / HopSeconds * 0.5));

    /// <summary>是否处于一次拖堂会话中。</summary>
    public bool IsActive => _active;

    /// <summary>老师最后被确认说话的绝对时刻（基于窗口时间轴）。</summary>
    public DateTime? LastMatchTime { get; private set; }

    /// <summary>本次会话的峰值 z（只有启用归一化的窗口参与统计，未启用时为 0）。</summary>
    public double PeakZ => _peakZ == double.MinValue ? 0 : _peakZ;

    /// <summary>会话开始（下课铃响）。</summary>
    public void StartSession(DateTime bellTime, double audioTimeSeconds)
    {
        _active = true;
        BellTime = bellTime;
        _bellTime = audioTimeSeconds;
        _hasBlock = false;
        _currentBlockIndex = 0;
        _blockWindows.Clear();
        _recentBlocks.Clear();
        LastMatchTime = null;
        _peakZ = double.MinValue;
    }

    public DateTime BellTime { get; private set; }

    /// <summary>停止会话并返回结果。dragSeconds 为 0 表示没有拖堂。</summary>
    public DragSessionResult StopSession()
    {
        // 末尾可能是半块：它只用来把结束时刻细化到最后一个达阈窗口，
        // 因此不要求达到完整块的窗口覆盖率（否则每次上课铃都会丢掉最后几秒）
        FlushBlock(finalBlock: true);
        _active = false;
        var last = LastMatchTime;
        return new DragSessionResult
        {
            BellTime = BellTime,
            LastMatchTime = last,
            DragSeconds = last is { } t ? Math.Max(0, (t - BellTime).TotalSeconds) : 0,
            PeakZ = PeakZ,
        };
    }

    /// <summary>送入一个窗口得分。</summary>
    public void OnWindow(WindowScore score)
    {
        if (!_active) return;

        if (score.HasZ && score.Z > _peakZ) _peakZ = score.Z;

        var value = score.HasZ ? score.Z : score.RawCosine;
        var hit = score.IsHit(ZThreshold, RawThreshold);

        var index = (int)Math.Floor((score.TimeSeconds - _bellTime) / BlockSeconds);
        if (!_hasBlock)
        {
            _hasBlock = true;
            _currentBlockIndex = index;
        }
        else if (index > _currentBlockIndex)
        {
            FlushBlock();
            _blockWindows.Clear();
            _currentBlockIndex = index;
        }

        _blockWindows.Add(new WindowSample(score.TimeSeconds, value, score.HasZ, hit));
    }

    private void FlushBlock(bool finalBlock = false)
    {
        // 整块都没有语音评估结果（例如全程静音）时不记录；这类块会造成块索引跳号，
        // 由下面的相邻性检查来打断"连续达标"，避免长静音把两段语音桥接起来
        if (!_hasBlock || _blockWindows.Count == 0) return;

        var start = _bellTime + _currentBlockIndex * BlockSeconds;
        var end = start + BlockSeconds;

        var zCount = 0;
        double zSum = 0;
        var rawCount = 0;
        double rawSum = 0;
        foreach (var w in _blockWindows)
        {
            if (w.FromZ)
            {
                zCount++;
                zSum += w.Value;
            }
            else
            {
                rawCount++;
                rawSum += w.Value;
            }
        }

        bool qualified;
        if (zCount > 0 && rawCount > 0)
            // z 与余弦量纲不同，不能混在一起求均值：两条通路任一达标即算达标
            qualified = zSum / zCount >= ZThreshold || rawSum / rawCount >= RawThreshold;
        else if (zCount > 0)
            qualified = zSum / zCount >= ZThreshold;
        else
            qualified = rawSum / rawCount >= RawThreshold;

        // 窗口太少的块（10 秒里只有一两声）不能算“老师在场”，否则会把两段短语音桥接起来
        var enoughWindows = _blockWindows.Count >= (finalBlock ? 2 : MinimumWindowsPerBlock);
        _recentBlocks.Add(new BlockStat(_currentBlockIndex, qualified && enoughWindows));

        // 只保留最近若干个块，避免无限增长
        var keep = Math.Max(MinConsecutiveBlocks + 2, 4);
        while (_recentBlocks.Count > keep) _recentBlocks.RemoveAt(0);

        if (_recentBlocks.Count < MinConsecutiveBlocks) return;

        var tail = _recentBlocks.Skip(_recentBlocks.Count - MinConsecutiveBlocks).ToList();

        // 块索引必须严格相邻，中间夹着整块静音（没有窗口）时不算连续
        for (var i = 1; i < tail.Count; i++)
        {
            if (tail[i].Index != tail[i - 1].Index + 1) return;
        }

        if (tail.Any(b => !b.Qualified)) return;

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
