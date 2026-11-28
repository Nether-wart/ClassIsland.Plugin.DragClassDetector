using System.Runtime.InteropServices;
using Concentus;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace ClassIsland.Plugin.DragClassDetector.Audio;

/// <summary>
/// 音频文件导入：把各种格式解码成 16kHz 单声道 float，供声纹注册使用。
/// </summary>
/// <remarks>
/// Windows Media Foundation 不支持 Ogg Opus（课堂录音常用格式，会抛 0xC00D36C4），
/// 因此 opus 走进程内的 Concentus 解码 + 自带的 Ogg 分页解析；
/// 其它格式仍交给 NAudio（wav/mp3/aiff/m4a 等）。
/// </remarks>
public static class AudioFileLoader
{
    public const int TargetSampleRate = 16000;

    /// <summary>默认最多解码 10 分钟——注册声纹只需要几分钟素材，长录音没必要全解。</summary>
    public const int DefaultMaxSeconds = 600;

    public static readonly string[] SupportedExtensions =
        [".wav", ".mp3", ".m4a", ".aac", ".flac", ".aiff", ".aif", ".opus", ".ogg"];

    /// <summary>加载音频文件为 16kHz 单声道样本。</summary>
    public static float[] LoadMono16k(string path, int maxSeconds = DefaultMaxSeconds, int skipSeconds = 0)
    {
        var extension = Path.GetExtension(path).ToLowerInvariant();
        return extension is ".opus" or ".ogg"
            ? LoadOggOpus(path, maxSeconds, skipSeconds)
            : LoadWithNaudio(path, maxSeconds, skipSeconds);
    }

    private static float[] LoadWithNaudio(string path, int maxSeconds, int skipSeconds)
    {
        using var reader = new AudioFileReader(path);
        var channels = reader.WaveFormat.Channels;
        var resampler = new WdlResamplingSampleProvider(reader.ToSampleProvider(), TargetSampleRate);
        var samples = ReadCapped(resampler, maxSeconds, skipSeconds);
        return channels == 1 ? samples : Downmix(samples, channels);
    }

    private static float[] LoadOggOpus(string path, int maxSeconds, int skipSeconds)
    {
        using var source = new OggOpusSampleProvider(path);
        var resampler = new WdlResamplingSampleProvider(source, TargetSampleRate);
        var samples = ReadCapped(resampler, maxSeconds, skipSeconds);
        return source.Channels == 1 ? samples : Downmix(samples, source.Channels);
    }

    private static float[] ReadCapped(ISampleProvider provider, int maxSeconds, int skipSeconds)
    {
        var rate = provider.WaveFormat.SampleRate;
        var channels = Math.Max(1, provider.WaveFormat.Channels);
        var buffer = new float[8192];

        // 先丢弃前 skipSeconds 秒（用于只取录音尾部）
        var skip = (long)Math.Max(0, skipSeconds) * rate * channels;
        while (skip > 0)
        {
            var read = provider.Read(buffer, 0, (int)Math.Min(buffer.Length, skip));
            if (read <= 0) return [];
            skip -= read;
        }

        var cap = maxSeconds <= 0 ? int.MaxValue : maxSeconds * rate * channels;
        var result = new List<float>(Math.Min(cap, 1 << 22));
        while (result.Count < cap)
        {
            var read = provider.Read(buffer, 0, Math.Min(buffer.Length, cap - result.Count));
            if (read <= 0) break;
            result.AddRange(buffer.AsSpan(0, read).ToArray());
        }
        return result.ToArray();
    }

    private static float[] Downmix(float[] interleaved, int channels)
    {
        var frames = interleaved.Length / channels;
        var mono = new float[frames];
        for (var i = 0; i < frames; i++)
        {
            double sum = 0;
            for (var c = 0; c < channels; c++) sum += interleaved[i * channels + c];
            mono[i] = (float)(sum / channels);
        }
        return mono;
    }

    /// <summary>
    /// 把 Ogg 容器里的 Opus 音频按需解码成 48kHz 采样流（opus 内部固定 48kHz）。
    /// 采用按需读取，避免把几十分钟的录音一次性展开到内存里。
    /// </summary>
    private sealed class OggOpusSampleProvider : ISampleProvider, IDisposable
    {
        private const int OpusSampleRate = 48000;
        private const int MaxFrameSamples = 5760; // 120ms @ 48kHz

        private readonly FileStream _stream;
        private readonly List<byte> _packet = new(4096);
        private readonly float[] _decoded = new float[MaxFrameSamples * 2];
        private readonly byte[] _pageHeader = new byte[27];
        private readonly byte[] _pageSegments = new byte[255];
        private byte[] _pageBody = [];
        private int _segmentIndex;
        private int _segmentCount;
        private int _bodyOffset;
        private IOpusDecoder? _decoder;
        private int _decodedOffset;
        private int _decodedCount;
        private bool _seenFirstPacket;
        private bool _finished;

        public int Channels { get; private set; } = 1;

        public WaveFormat WaveFormat { get; private set; } = WaveFormat.CreateIeeeFloatWaveFormat(OpusSampleRate, 1);

        public OggOpusSampleProvider(string path)
        {
            _stream = File.OpenRead(path);
            // 先读若干页，拿到 OpusHead 才能确定声道数
            PrimeDecoder();
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(OpusSampleRate, Channels);
        }

        /// <summary>预读页直到建立解码器，保证 Channels 在构造后可用。</summary>
        private void PrimeDecoder()
        {
            while (_decoder == null && !_finished)
            {
                if (!FillDecoded()) break;
            }
            _decodedOffset = 0;
            _decodedCount = 0;
        }

        public int Read(float[] buffer, int offset, int count)
        {
            var written = 0;
            while (written < count)
            {
                if (_decodedOffset >= _decodedCount)
                {
                    if (!FillDecoded()) break;
                }

                var available = _decodedCount - _decodedOffset;
                var take = Math.Min(available, count - written);
                Array.Copy(_decoded, _decodedOffset, buffer, offset + written, take);
                _decodedOffset += take;
                written += take;
            }
            return written;
        }

        /// <summary>解码下一帧到 _decoded；返回 false 表示已到文件末尾。</summary>
        private bool FillDecoded()
        {
            while (!_finished)
            {
                if (!ReadPacket()) return false;
                if (_packet.Count == 0) continue;

                var span = CollectionsMarshal.AsSpan(_packet);

                if (!_seenFirstPacket)
                {
                    _seenFirstPacket = true;
                    if (!span.StartsWith("OpusHead"u8))
                        throw new InvalidDataException("不是 Ogg Opus 文件（缺少 OpusHead）。");
                    if (span.Length >= 10) Channels = span[9];
                    if (Channels is < 1 or > 2)
                        throw new NotSupportedException($"暂不支持 {Channels} 声道的 Opus 音频。");
                    _packet.Clear();
                    continue;
                }

                if (span.StartsWith("OpusTags"u8))
                {
                    _packet.Clear();
                    continue;
                }

                _decoder ??= OpusCodecFactory.CreateDecoder(OpusSampleRate, Channels);
                var samples = _decoder.Decode(span, _decoded, MaxFrameSamples, false);
                _packet.Clear();
                if (samples <= 0) continue;

                _decodedOffset = 0;
                _decodedCount = samples * Channels;
                return true;
            }
            return false;
        }

        /// <summary>
        /// 从流里拼出下一个完整的 Ogg 包。
        /// 一页通常包含多个包，必须把页内剩余段留到下一次调用继续消费，否则会丢掉大部分音频。
        /// </summary>
        private bool ReadPacket()
        {
            while (!_finished)
            {
                // 先消费当前页里尚未处理的段
                while (_segmentIndex < _segmentCount)
                {
                    var length = _pageSegments[_segmentIndex++];
                    for (var j = 0; j < length; j++) _packet.Add(_pageBody[_bodyOffset + j]);
                    _bodyOffset += length;

                    if (length < 255) return true; // 包结束
                    // 段长 255 表示包未结束，继续拼接
                }

                if (!ReadNextPage()) { _finished = true; return false; }
            }
            return false;
        }

        /// <summary>读取下一个 Ogg 页到页缓冲区。</summary>
        private bool ReadNextPage()
        {
            if (!ReadExactly(_pageHeader, 27)) return false;

            if (_pageHeader[0] != (byte)'O' || _pageHeader[1] != (byte)'g' ||
                _pageHeader[2] != (byte)'g' || _pageHeader[3] != (byte)'S')
                throw new InvalidDataException("Ogg 页头无效（找不到 OggS）。");

            _segmentCount = _pageHeader[26];
            if (_segmentCount > 0 && !ReadExactly(_pageSegments, _segmentCount)) return false;

            var bodyLength = 0;
            for (var i = 0; i < _segmentCount; i++) bodyLength += _pageSegments[i];

            _pageBody = new byte[bodyLength];
            if (bodyLength > 0 && !ReadExactly(_pageBody, bodyLength)) return false;

            _segmentIndex = 0;
            _bodyOffset = 0;
            return true;
        }

        private bool ReadExactly(byte[] buffer, int count)
        {
            var read = 0;
            while (read < count)
            {
                var n = _stream.Read(buffer, read, count - read);
                if (n <= 0) return false;
                read += n;
            }
            return true;
        }

        public void Dispose() => _stream.Dispose();
    }
}




