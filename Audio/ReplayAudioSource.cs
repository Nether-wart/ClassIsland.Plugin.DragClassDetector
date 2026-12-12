using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ClassIsland.Plugin.DragClassDetector.Audio;

/// <summary>
/// 验证用音频源：把一个音频文件当作麦克风，按实时速度送出 10ms 块。
/// </summary>
/// <remarks>
/// 只在设置了环境变量 <c>DRAGCLASS_TEST_AUDIO_FILE</c> 时启用，正式检测仍然走 WASAPI。
/// 用途是在没有可控麦克风输入的环境里跑完整的检测管线（VAD → 说话人嵌入 → 判定 → 落库）。
/// </remarks>
public sealed class ReplayAudioSource : IAudioSource
{
    private readonly string _path;
    private readonly double _gain;
    private volatile bool _running;
    private Thread? _thread;

    public ReplayAudioSource(string path, double gain = 1.0)
    {
        _path = path;
        _gain = gain <= 0 ? 1.0 : gain;
        DeviceName = $"文件回放：{Path.GetFileName(path)}";
    }

    public event Action<float[]>? SamplesAvailable;

    public event Action<Exception>? Failed;

    /// <summary>音频全部送出后触发（用于让检测服务结束本节会话）。</summary>
    public event Action? Completed;

    public string DeviceName { get; }

    public void Start()
    {
        if (_running) return;
        _running = true;
        _thread = new Thread(Run)
        {
            IsBackground = true,
            Name = "DragClassDetector.FileAudio",
        };
        _thread.Start();
    }

    // 默认的 Sleep 粒度约 15ms，装在 10ms 的块上会让回放慢到 0.6 倍速，
    // 判定用的却是真实时钟，必须把定时器精度提到 1ms 才能对齐
    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    private static extern uint TimeBeginPeriod(uint milliseconds);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    private static extern uint TimeEndPeriod(uint milliseconds);

    private void Run()
    {
        TimeBeginPeriod(1);
        try
        {
            // maxSeconds: 0 表示整段加载；验证素材只有几分钟
            var samples = AudioFileLoader.LoadMono16k(_path, 0);
            if (samples.Length == 0)
                throw new InvalidOperationException($"音频文件没有可解码的内容：{_path}");

            const int chunk = 160; // 10ms @ 16kHz
            var clock = Stopwatch.StartNew();
            var buffer = new float[chunk];
            for (var i = 0; i + chunk <= samples.Length && _running; i += chunk)
            {
                for (var j = 0; j < chunk; j++) buffer[j] = (float)(samples[i + j] * _gain);

                // 按绝对时间配速：Sleep 只会睡过头，剩下的用自旋补齐
                var due = (i + chunk) / (double)AudioFileLoader.TargetSampleRate;
                var wait = due - clock.Elapsed.TotalSeconds;
                if (wait > 0.003) Thread.Sleep((int)((wait - 0.002) * 1000));
                while (_running && clock.Elapsed.TotalSeconds < due) Thread.SpinWait(80);

                SamplesAvailable?.Invoke((float[])buffer.Clone());
            }

            if (_running) Completed?.Invoke();
        }
        catch (Exception ex)
        {
            Failed?.Invoke(ex);
        }
        finally
        {
            TimeEndPeriod(1);
            _running = false;
        }
    }

    public void Dispose()
    {
        _running = false;
        try
        {
            _thread?.Join(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // 忽略
        }
        _thread = null;
    }
}
