using System.Text;
using System.Text.Json;

namespace ClassIsland.Plugin.DragClassDetector.Recognition;

/// <summary>
/// AS-norm 用的背景集：保存大量「非目标老师」的说话人嵌入，用于把余弦分数归一化成 z 分数。
/// </summary>
/// <remarks>
/// 只用原始余弦阈值化在真实教室音频上不可用（同一教室、同一麦克风会带来强烈的通道偏置，
/// 不同老师也能拿到 0.45~0.63 的余弦值）。归一化后的分离度（d'）可从 2.1 提升到 4.7。
/// 背景集必须包含多个说话人才有效：单一说话人的背景集反而会让效果变差。
/// </remarks>
public sealed class BackgroundModel
{
    private readonly object _sync = new();
    private readonly List<float[]> _samples = [];
    private readonly int _capacity;
    private readonly int _minCount;

    public BackgroundModel(int capacity = 8000, int minCount = 500)
    {
        _capacity = Math.Max(64, capacity);
        _minCount = Math.Max(1, minCount);
    }

    public int Count
    {
        get
        {
            lock (_sync) return _samples.Count;
        }
    }

    /// <summary>背景集是否已足够用于归一化。</summary>
    public bool IsReady
    {
        get
        {
            lock (_sync) return _samples.Count >= _minCount;
        }
    }

    /// <summary>加入一条嵌入。满了以后按先进先出淘汰。</summary>
    public void Add(float[] embedding)
    {
        if (embedding.Length == 0) return;
        lock (_sync)
        {
            _samples.Add(embedding);
            while (_samples.Count > _capacity) _samples.RemoveAt(0);
        }
    }

    /// <summary>
    /// 背景集里是否已有与给定嵌入几乎相同的样本。
    /// 同一段语音会被连续多个滑窗重复提取，不去重的话同一句话能占掉几十条名额。
    /// </summary>
    public bool IsNearDuplicate(float[] embedding, double maxCosine = 0.95)
    {
        lock (_sync)
        {
            foreach (var sample in _samples)
            {
                double cos = 0;
                var n = Math.Min(sample.Length, embedding.Length);
                for (var i = 0; i < n; i++) cos += (double)sample[i] * embedding[i];
                if (cos >= maxCosine) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// 计算某条嵌入与背景集的余弦均值/标准差，用于把原始余弦归一化为 z 分数。
    /// 背景集不足时返回 false，调用方应退回保守的原始余弦阈值。
    /// </summary>
    public bool TryNormalize(float[] embedding, float rawScore, out double z)
    {
        z = 0;
        float[][] snapshot;
        lock (_sync)
        {
            if (_samples.Count < _minCount) return false;
            snapshot = _samples.ToArray();
        }

        double sum = 0, sumSq = 0;
        foreach (var sample in snapshot)
        {
            double cos = 0;
            var n = Math.Min(sample.Length, embedding.Length);
            for (var i = 0; i < n; i++) cos += (double)sample[i] * embedding[i];
            sum += cos;
            sumSq += cos * cos;
        }

        var mean = sum / snapshot.Length;
        var variance = sumSq / snapshot.Length - mean * mean;
        var sd = Math.Sqrt(Math.Max(variance, 1e-6));
        z = (rawScore - mean) / sd;
        return true;
    }

    public void Clear()
    {
        lock (_sync) _samples.Clear();
    }

    // ---------------------------------------------------------------- 持久化

    public void Save(string path)
    {
        float[][] snapshot;
        lock (_sync)
        {
            if (_samples.Count == 0) return;
            // 先取快照再写盘：避免长时间持锁阻塞音频线程
            snapshot = _samples.ToArray();
        }

        // 原子写：写到一半被中断时旧文件仍然完整，不会退化成空背景集
        Storage.AtomicFile.Write(path, stream =>
        {
            using var bw = new BinaryWriter(stream, Encoding.UTF8, true);
            bw.Write(snapshot[0].Length);
            bw.Write(snapshot.Length);
            foreach (var e in snapshot)
                foreach (var v in e)
                    bw.Write(v);
        });
    }

    public void Load(string path)
    {
        if (!File.Exists(path)) return;
        try
        {
            using var fs = File.OpenRead(path);
            using var br = new BinaryReader(fs);
            var dim = br.ReadInt32();
            var count = br.ReadInt32();
            if (dim <= 0 || count <= 0 || dim > 4096) return;

            lock (_sync)
            {
                _samples.Clear();
                for (var i = 0; i < count && i < _capacity; i++)
                {
                    var e = new float[dim];
                    for (var d = 0; d < dim; d++) e[d] = br.ReadSingle();
                    _samples.Add(e);
                }
            }
        }
        catch
        {
            // 背景集损坏时按空处理，会在运行中重新累积
        }
    }
}

/// <summary>老师声纹档案。</summary>
public sealed class TeacherProfile
{
    /// <summary>档案 ID（文件名）。</summary>
    public string Id { get; set; } = "";

    /// <summary>老师姓名。</summary>
    public string Name { get; set; } = "";

    /// <summary>科目名，用于按当节课自动匹配。</summary>
    public string Subject { get; set; } = "";

    /// <summary>归一化后的质心嵌入。</summary>
    public float[] Centroid { get; set; } = [];

    /// <summary>注册片段数与平均时长，用于界面回显质量。</summary>
    public int ClipCount { get; set; }

    /// <summary>留一相似度均值，衡量注册质量（建议 ≥ 0.6）。</summary>
    public double LeaveOneOutMean { get; set; }

    /// <summary>留一相似度标准差。</summary>
    public double LeaveOneOutSd { get; set; }

    /// <summary>建议阈值（均值 − 3σ，限幅）。</summary>
    public double SuggestedThreshold { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.Now;

    public static TeacherProfile? Load(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<TeacherProfile>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    public void Save(string path) =>
        File.WriteAllText(path, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
}
