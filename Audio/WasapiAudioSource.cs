using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace ClassIsland.Plugin.DragClassDetector.Audio;

/// <summary>
/// 从指定 WASAPI 采集设备读取音频，统一转换为 16kHz 单声道 float 并回调。
/// </summary>
public sealed class WasapiAudioSource : IAudioSource
{
    /// <summary>识别模型要求的采样率。</summary>
    public const int TargetSampleRate = 16000;

    private readonly string? _deviceId;
    private readonly double _gain;

    private MMDevice? _device;
    private WasapiCapture? _capture;
    private BufferedWaveProvider? _buffer;
    private Thread? _readerThread;
    private volatile bool _running;

    /// <summary>每 10ms 触发一次，参数为 16kHz 单声道样本。</summary>
    public event Action<float[]>? SamplesAvailable;

    /// <summary>采集过程中的错误。</summary>
    public event Action<Exception>? Failed;

    public WasapiAudioSource(string? deviceId, double gain = 1.0)
    {
        _deviceId = deviceId;
        _gain = gain <= 0 ? 1.0 : gain;
    }

    public bool IsRunning => _running;

    public string DeviceName { get; private set; } = "";

    public void Start()
    {
        if (_running) return;

        _device = AudioDevices.Open(_deviceId) ?? throw new InvalidOperationException("没有找到可用的录音设备");
        DeviceName = _device.FriendlyName;

        // 共享模式下必须使用设备混音格式，重采样在读取线程里做
        _capture = new WasapiCapture(_device, true, 20);
        _buffer = new BufferedWaveProvider(_capture.WaveFormat)
        {
            BufferDuration = TimeSpan.FromSeconds(3),
            DiscardOnBufferOverflow = true,
        };

        _capture.DataAvailable += OnDataAvailable;
        _capture.RecordingStopped += OnRecordingStopped;
        _capture.StartRecording();

        _running = true;
        _readerThread = new Thread(ReadLoop)
        {
            IsBackground = true,
            Name = "DragClassDetector.AudioReader",
        };
        _readerThread.Start();
    }

    private void OnDataAvailable(object? sender, WaveInEventArgs e)
    {
        try
        {
            _buffer?.AddSamples(e.Buffer, 0, e.BytesRecorded);
        }
        catch (Exception ex)
        {
            Failed?.Invoke(ex);
        }
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null) Failed?.Invoke(e.Exception);
        _running = false;
    }

    private void ReadLoop()
    {
        try
        {
            var provider = _buffer!.ToSampleProvider();
            var resampler = new WdlResamplingSampleProvider(provider, TargetSampleRate);
            var channels = Math.Max(1, resampler.WaveFormat.Channels);
            const int framesPerChunk = TargetSampleRate / 100; // 10ms
            var buffer = new float[framesPerChunk * channels];

            while (_running)
            {
                var read = resampler.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    Thread.Sleep(5);
                    continue;
                }

                var frames = read / channels;
                if (frames <= 0) continue;

                var mono = new float[frames];
                for (var i = 0; i < frames; i++)
                {
                    double sum = 0;
                    for (var c = 0; c < channels; c++) sum += buffer[i * channels + c];
                    mono[i] = (float)(sum / channels * _gain);
                }

                SamplesAvailable?.Invoke(mono);
            }
        }
        catch (Exception ex)
        {
            Failed?.Invoke(ex);
            _running = false;
        }
    }

    public void Dispose()
    {
        _running = false;

        try
        {
            if (_capture != null)
            {
                _capture.DataAvailable -= OnDataAvailable;
                _capture.RecordingStopped -= OnRecordingStopped;
                _capture.StopRecording();
                _capture.Dispose();
            }
        }
        catch
        {
            // 设备被拔出时停止录制会抛异常，忽略
        }

        _capture = null;

        try
        {
            _readerThread?.Join(TimeSpan.FromSeconds(2));
        }
        catch
        {
            // 忽略
        }

        _readerThread = null;
        _device?.Dispose();
        _device = null;
        _buffer = null;
    }
}
