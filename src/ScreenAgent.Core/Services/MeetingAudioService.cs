using NAudio.CoreAudioApi;
using NAudio.Wave;
using ScreenAgent.Core.Infrastructure;

namespace ScreenAgent.Core.Services;

public sealed class AudioDeviceInfo
{
    public int Index { get; set; }
    public string Name { get; set; } = string.Empty;
    public bool IsDefault { get; set; }
    public bool IsInput { get; set; }
}

/// <summary>
/// Dual audio capture: microphone via WaveInEvent (16 kHz mono PCM16) and system audio via
/// WASAPI loopback (converted/resampled to 16 kHz mono PCM16). Emits chunks tagged "you" / "them".
/// </summary>
public sealed class MeetingAudioService : IDisposable
{
    public const int TargetSampleRate = 16000;
    private readonly IAppLogger _logger;
    private readonly object _gate = new();
    private WaveInEvent? _mic;
    private WasapiLoopbackCapture? _loopback;
    private bool _micRunning;
    private bool _loopbackRunning;
    private int _micDeviceNumber = -1;
    private string? _outputDeviceId;
    private long _lastLevelTick;
    private long _bytesCaptured;
    private readonly List<string> _warnings = new();

    public event Action<string, byte[]>? AudioChunk;
    public event Action<string, float>? LevelChanged;
    public event Action<bool>? CaptureStateChanged;

    public bool IsCapturing => _micRunning || _loopbackRunning;
    public bool MicRunning => _micRunning;
    public bool LoopbackRunning => _loopbackRunning;
    public string Source { get; private set; } = "both";
    public long BytesCaptured => Interlocked.Read(ref _bytesCaptured);
    public IReadOnlyList<string> Warnings { get { lock (_gate) return _warnings.ToList(); } }
    public int MicLevelPercent { get; private set; }
    public int SystemLevelPercent { get; private set; }

    public MeetingAudioService(IAppLogger logger)
    {
        _logger = logger;
    }

    public static IReadOnlyList<AudioDeviceInfo> ListMicrophones()
    {
        var list = new List<AudioDeviceInfo>();
        try
        {
            for (var i = 0; i < WaveInEvent.DeviceCount; i++)
            {
                var caps = WaveInEvent.GetCapabilities(i);
                list.Add(new AudioDeviceInfo { Index = i, Name = caps.ProductName, IsDefault = i == 0, IsInput = true });
            }
        }
        catch { }
        return list;
    }

    public static IReadOnlyList<AudioDeviceInfo> ListOutputs()
    {
        var list = new List<AudioDeviceInfo>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            var defaultDevice = enumerator.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
                ? enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
                : null;
            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            var index = 0;
            foreach (var d in devices)
            {
                list.Add(new AudioDeviceInfo
                {
                    Index = index++,
                    Name = d.FriendlyName,
                    IsDefault = defaultDevice is not null && d.ID == defaultDevice.ID,
                    IsInput = false
                });
                d.Dispose();
            }
            defaultDevice?.Dispose();
        }
        catch { }
        return list;
    }

    public void SelectMicrophone(int index)
    {
        lock (_gate) _micDeviceNumber = index;
    }

    public void SelectOutput(string? deviceId)
    {
        lock (_gate) _outputDeviceId = string.IsNullOrWhiteSpace(deviceId) ? null : deviceId;
    }

    public Task StartAsync(string source = "both", CancellationToken ct = default)
    {
        lock (_gate)
        {
            StopLocked();
            Source = (source ?? "both").Trim().ToLowerInvariant() switch
            {
                "mic" or "microphone" or "you" => "mic",
                "system" or "loopback" or "them" => "system",
                _ => "both"
            };
            _warnings.Clear();
            if (Source is "both" or "mic") StartMicLocked();
            if (Source is "both" or "system") StartLoopbackLocked();
        }
        CaptureStateChanged?.Invoke(IsCapturing);
        _logger.Log("INFO", $"Audio capture started (source={Source}, mic={_micRunning}, system={_loopbackRunning}).");
        return Task.CompletedTask;
    }

    public Task StopAsync()
    {
        lock (_gate) StopLocked();
        CaptureStateChanged?.Invoke(IsCapturing);
        return Task.CompletedTask;
    }

    private void StartMicLocked()
    {
        try
        {
            var deviceNumber = _micDeviceNumber >= 0 && _micDeviceNumber < WaveInEvent.DeviceCount ? _micDeviceNumber : 0;
            var waveIn = new WaveInEvent
            {
                DeviceNumber = deviceNumber,
                WaveFormat = new WaveFormat(TargetSampleRate, 16, 1),
                BufferMilliseconds = 100,
                NumberOfBuffers = 4
            };
            waveIn.DataAvailable += OnMicDataAvailable;
            waveIn.RecordingStopped += (_, e) =>
            {
                if (e.Exception is not null) _logger.Log("WARN", "Microphone recording stopped: " + e.Exception.Message);
            };
            waveIn.StartRecording();
            _mic = waveIn;
            _micRunning = true;
        }
        catch (Exception ex)
        {
            _micRunning = false;
            _mic = null;
            lock (_gate) _warnings.Add("Microphone unavailable: " + ex.Message);
            _logger.Log("WARN", "Microphone capture could not start: " + ex.Message);
        }
    }

    private void StartLoopbackLocked()
    {
        try
        {
            MMDevice? device = null;
            if (!string.IsNullOrWhiteSpace(_outputDeviceId))
            {
                try
                {
                    using var enumerator = new MMDeviceEnumerator();
                    device = enumerator.GetDevice(_outputDeviceId);
                }
                catch { device = null; }
            }
            var capture = device is not null ? new WasapiLoopbackCapture(device) : new WasapiLoopbackCapture();
            capture.DataAvailable += OnLoopbackDataAvailable;
            capture.RecordingStopped += (_, e) =>
            {
                if (e.Exception is not null) _logger.Log("WARN", "System audio recording stopped: " + e.Exception.Message);
            };
            capture.StartRecording();
            _loopback = capture;
            _loopbackRunning = true;
        }
        catch (Exception ex)
        {
            _loopbackRunning = false;
            _loopback = null;
            lock (_gate) _warnings.Add("System audio loopback unavailable: " + ex.Message);
            _logger.Log("WARN", "System audio capture could not start: " + ex.Message);
        }
    }

    private void StopLocked()
    {
        if (_mic is not null)
        {
            try { _mic.StopRecording(); } catch { }
            try { _mic.DataAvailable -= OnMicDataAvailable; _mic.Dispose(); } catch { }
            _mic = null;
        }
        if (_loopback is not null)
        {
            try { _loopback.StopRecording(); } catch { }
            try { _loopback.DataAvailable -= OnLoopbackDataAvailable; _loopback.Dispose(); } catch { }
            _loopback = null;
        }
        _micRunning = false;
        _loopbackRunning = false;
    }

    private void OnMicDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0) return;
        var chunk = new byte[e.BytesRecorded];
        Buffer.BlockCopy(e.Buffer, 0, chunk, 0, e.BytesRecorded);
        Interlocked.Add(ref _bytesCaptured, chunk.Length);
        EmitLevel("you", chunk, isFloat: false, channels: 1);
        try { AudioChunk?.Invoke("you", chunk); } catch (Exception ex) { _logger.Log("ERROR", "Audio chunk handler failed", ex); }
    }

    private void OnLoopbackDataAvailable(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded <= 0 || _loopback is null) return;
        try
        {
            var format = _loopback.WaveFormat;
            var pcm = ConvertToPcm16Mono16k(e.Buffer, e.BytesRecorded, format);
            if (pcm.Length == 0) return;
            Interlocked.Add(ref _bytesCaptured, pcm.Length);
            EmitLevel("them", pcm, isFloat: false, channels: 1);
            AudioChunk?.Invoke("them", pcm);
        }
        catch (Exception ex)
        {
            _logger.Log("DEBUG", "Loopback conversion failed: " + ex.Message);
        }
    }

    private void EmitLevel(string speaker, byte[] pcm16, bool isFloat, int channels)
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastLevelTick);
        if (now - last < 90) return;
        Interlocked.Exchange(ref _lastLevelTick, now);
        double sum = 0;
        var samples = pcm16.Length / 2;
        if (samples == 0) return;
        for (var i = 0; i < samples; i++)
        {
            short s = (short)(pcm16[i * 2] | (pcm16[i * 2 + 1] << 8));
            sum += (double)s * s;
        }
        var rms = Math.Sqrt(sum / samples) / 32768.0;
        var percent = (int)Math.Clamp(Math.Sqrt(rms) * 140.0, 0, 100);
        if (speaker == "you") MicLevelPercent = percent; else SystemLevelPercent = percent;
        try { LevelChanged?.Invoke(speaker, percent); } catch { }
    }

    /// <summary>Converts IEEE-float (or PCM) multi-channel audio at any rate into 16 kHz mono PCM16 via linear interpolation.</summary>
    public static byte[] ConvertToPcm16Mono16k(byte[] buffer, int bytesRecorded, WaveFormat format)
    {
        var channels = Math.Max(1, format.Channels);
        var isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat || format.BitsPerSample == 32;
        var bytesPerSample = Math.Max(2, format.BitsPerSample / 8);
        var frameBytes = bytesPerSample * channels;
        if (frameBytes <= 0) return Array.Empty<byte>();
        var frames = bytesRecorded / frameBytes;
        if (frames <= 0) return Array.Empty<byte>();
        var ratio = format.SampleRate / (double)TargetSampleRate;
        var outFrames = ratio <= 0 ? frames : Math.Max(1, (int)(frames / ratio));

        float SampleAt(int frame)
        {
            double sum = 0;
            var baseIndex = frame * frameBytes;
            for (var c = 0; c < channels; c++)
            {
                var offset = baseIndex + c * bytesPerSample;
                if (offset + bytesPerSample > bytesRecorded) break;
                if (isFloat) sum += BitConverter.ToSingle(buffer, offset);
                else if (bytesPerSample == 2) sum += BitConverter.ToInt16(buffer, offset) / 32768f;
                else if (bytesPerSample == 3)
                {
                    var v = buffer[offset] | (buffer[offset + 1] << 8) | ((sbyte)buffer[offset + 2] << 16);
                    sum += v / 8388608f;
                }
                else if (bytesPerSample == 4) sum += BitConverter.ToInt32(buffer, offset) / 2147483648f;
            }
            return (float)(sum / channels);
        }

        var result = new byte[outFrames * 2];
        for (var i = 0; i < outFrames; i++)
        {
            var srcPos = i * ratio;
            var i0 = Math.Min(frames - 1, (int)srcPos);
            var i1 = Math.Min(frames - 1, i0 + 1);
            var frac = (float)(srcPos - i0);
            var value = SampleAt(i0) * (1 - frac) + SampleAt(i1) * frac;
            var s = (short)Math.Clamp(value * 32767f, short.MinValue, short.MaxValue);
            result[i * 2] = (byte)(s & 0xFF);
            result[i * 2 + 1] = (byte)((s >> 8) & 0xFF);
        }
        return result;
    }

    public static byte[] BuildWav(byte[] pcm16, int sampleRate = TargetSampleRate, int channels = 1)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, System.Text.Encoding.ASCII, leaveOpen: true);
        var dataLen = pcm16.Length;
        w.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        w.Write(36 + dataLen);
        w.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
        w.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
        w.Write(16);
        w.Write((short)1);
        w.Write((short)channels);
        w.Write(sampleRate);
        w.Write(sampleRate * channels * 2);
        w.Write((short)(channels * 2));
        w.Write((short)16);
        w.Write(System.Text.Encoding.ASCII.GetBytes("data"));
        w.Write(dataLen);
        w.Write(pcm16);
        w.Flush();
        return ms.ToArray();
    }

    public void Dispose()
    {
        lock (_gate) StopLocked();
    }
}
