using System.Diagnostics;
using System.Runtime.Versioning;
using Hearth.Core.Services.Meetings;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Hearth.Computer.Audio;

/// <summary>
/// Windows: records what the computer plays with WASAPI loopback (both the default speakers and the default
/// communications device, when those differ, since call apps often use the latter) plus the default communications
/// microphone. Each source is turned into 16 kHz mono as it arrives, so an hour costs about 115 MB per source on disk.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsAudioCapture : IAudioCapture
{
    public string? Problem()
    {
        try
        {
            using var devices = new MMDeviceEnumerator();
            return devices.HasDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia)
                ? null : "This computer has no speakers or headset turned on to record from.";
        }
        catch (Exception ex) { return "Windows audio isn't available: " + ex.Message; }
    }

    public Task<IAudioRecording> StartAsync(string folder, bool microphone, CancellationToken ct) =>
        Task.FromResult<IAudioRecording>(WindowsRecording.Start(folder, microphone));

    public Task<bool> RecoverAsync(string folder, CancellationToken ct) => Task.Run(() => WavFile.FinishRecording(folder), ct);
}

[SupportedOSPlatform("windows")]
internal sealed class WindowsRecording : IAudioRecording
{
    private readonly string _folder;
    private readonly List<Track> _tracks;

    private WindowsRecording(string folder, List<Track> tracks, bool microphone, string sources)
    {
        _folder = folder;
        _tracks = tracks;
        Microphone = microphone;
        Sources = sources;
    }

    public bool Microphone { get; }
    public string Sources { get; }
    public double? Level => _tracks.Max(t => t.Level);
    public string? Error => _tracks.Select(t => t.Error).FirstOrDefault(e => e is not null);

    public static WindowsRecording Start(string folder, bool microphone)
    {
        using var devices = new MMDeviceEnumerator();
        var clock = Stopwatch.StartNew();
        var tracks = new List<Track>();
        var names = new List<string>();
        try
        {
            // What the computer plays: the default speakers, and the communications device when it's a different one.
            var render = new List<MMDevice> { devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia) };
            if (devices.HasDefaultAudioEndpoint(DataFlow.Render, Role.Communications)
                && devices.GetDefaultAudioEndpoint(DataFlow.Render, Role.Communications) is var comms && comms.ID != render[0].ID)
                render.Add(comms);
            foreach (var device in render)
            {
                tracks.Add(new Track(new WasapiLoopbackCapture(device), Path.Combine(folder, $"track-{tracks.Count}.wav"), clock));
                names.Add(device.FriendlyName);
            }
            var withMic = false;
            if (microphone && devices.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Communications))
            {
                var mic = devices.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
                tracks.Add(new Track(new WasapiCapture(mic), Path.Combine(folder, $"track-{tracks.Count}.wav"), clock));
                names.Add(mic.FriendlyName);
                withMic = true;
            }
            foreach (var t in tracks) t.Start();
            var sources = string.Join(" and ", names) + (microphone && !withMic ? " (no microphone found)" : "");
            return new WindowsRecording(folder, tracks, withMic, sources);
        }
        catch
        {
            foreach (var t in tracks) t.Dispose();
            throw;
        }
    }

    public async Task StopAsync(CancellationToken ct)
    {
        await Task.WhenAll(_tracks.Select(t => t.StopAsync()));
        foreach (var t in _tracks) t.Dispose();
        await Task.Run(() =>
        {
            if (!WavFile.FinishRecording(_folder)) throw new InvalidOperationException("Nothing was recorded.");
        }, ct);
    }

    /// <summary>One source: captured, turned into 16 kHz mono and written to its own file as it arrives.</summary>
    private sealed class Track : IDisposable
    {
        private const int Rate = AudioFiles.SampleRate;
        private readonly IWaveIn _capture;
        private readonly Stopwatch _clock;
        private readonly BufferedWaveProvider _input;
        private readonly ISampleProvider _mono16k;
        private readonly WaveFileWriter _writer;
        private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly object _lock = new();
        private readonly float[] _samples = new float[Rate];
        private long _written;
        private long _lastData;
        private double _peak;
        private DateTime _lastFlush = DateTime.UtcNow;
        private bool _closed;

        public string? Error { get; private set; }

        /// <summary>How loud the last bit was, 0–1; 0 once nothing has come for a moment (loopback goes quiet in silence).</summary>
        public double Level => Stopwatch.GetElapsedTime(Interlocked.Read(ref _lastData)).TotalMilliseconds < 400 ? _peak : 0;

        public Track(IWaveIn capture, string path, Stopwatch clock)
        {
            _capture = capture;
            _clock = clock;
            var f = capture.WaveFormat;
            // Shared-mode audio is 32-bit float; the bytes are the same whatever the header calls them, so describe them
            // plainly (NAudio's converters don't read every "extensible" variant).
            var plain = f.BitsPerSample == 32 && f.Encoding != WaveFormatEncoding.Pcm
                ? WaveFormat.CreateIeeeFloatWaveFormat(f.SampleRate, f.Channels)
                : new WaveFormat(f.SampleRate, f.BitsPerSample, f.Channels);
            _input = new BufferedWaveProvider(plain) { BufferDuration = TimeSpan.FromSeconds(30), DiscardOnBufferOverflow = true, ReadFully = false };
            var mono = new DownmixToMono(_input.ToSampleProvider());
            _mono16k = mono.WaveFormat.SampleRate == Rate ? mono : new WdlResamplingSampleProvider(mono, Rate);
            _writer = new WaveFileWriter(path, new WaveFormat(Rate, 16, 1));
            capture.DataAvailable += OnData;
            capture.RecordingStopped += (_, e) =>
            {
                if (e.Exception is not null) Error = e.Exception.Message;
                _stopped.TrySetResult();
            };
        }

        public void Start() => _capture.StartRecording();

        private void OnData(object? sender, WaveInEventArgs e)
        {
            lock (_lock)
            {
                if (_closed || e.BytesRecorded == 0) return;
                // Loopback sends nothing while the computer is silent: fill the gap so every source stays in step.
                var arrived = e.BytesRecorded / (double)_capture.WaveFormat.AverageBytesPerSecond;
                var due = (long)((_clock.Elapsed.TotalSeconds - arrived) * Rate);
                if (due - _written > Rate / 5) WriteSilence(due - _written);
                _input.AddSamples(e.Buffer, 0, e.BytesRecorded);
                Drain();
                Interlocked.Exchange(ref _lastData, Stopwatch.GetTimestamp());
                if ((DateTime.UtcNow - _lastFlush).TotalSeconds >= 10)
                {
                    _writer.Flush(); // keeps the header right, so a crash loses seconds, not the meeting
                    _lastFlush = DateTime.UtcNow;
                }
            }
        }

        private void Drain()
        {
            double peak = 0;
            int n;
            while ((n = _mono16k.Read(_samples, 0, _samples.Length)) > 0)
            {
                for (var i = 0; i < n; i++) peak = Math.Max(peak, Math.Abs(_samples[i]));
                _writer.WriteSamples(_samples, 0, n);
                _written += n;
            }
            _peak = Math.Min(1, peak);
        }

        private void WriteSilence(long samples)
        {
            var zeros = new float[Math.Min(samples, Rate)];
            for (var left = samples; left > 0; left -= zeros.Length)
            {
                var n = (int)Math.Min(left, zeros.Length);
                _writer.WriteSamples(zeros, 0, n);
                _written += n;
            }
        }

        public async Task StopAsync()
        {
            try { _capture.StopRecording(); }
            catch (Exception ex) { Error ??= ex.Message; _stopped.TrySetResult(); }
            await Task.WhenAny(_stopped.Task, Task.Delay(TimeSpan.FromSeconds(3)));
            lock (_lock)
            {
                if (_closed) return;
                Drain();
                _closed = true;
            }
        }

        public void Dispose()
        {
            lock (_lock) { _closed = true; }
            _capture.DataAvailable -= OnData;
            try { _capture.Dispose(); } catch { /* the device may be gone */ }
            _writer.Dispose();
        }
    }

    /// <summary>Any number of channels to one: stereo is averaged; surround is summed and scaled so speech isn't lost.</summary>
    private sealed class DownmixToMono(ISampleProvider source) : ISampleProvider
    {
        private readonly int _channels = source.WaveFormat.Channels;
        private float[] _buffer = [];

        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(source.WaveFormat.SampleRate, 1);

        public int Read(float[] buffer, int offset, int count)
        {
            if (_channels == 1) return source.Read(buffer, offset, count);
            var needed = count * _channels;
            if (_buffer.Length < needed) _buffer = new float[needed];
            var read = source.Read(_buffer, 0, needed) / _channels;
            var scale = _channels == 2 ? 0.5f : 1f / MathF.Sqrt(_channels);
            for (var i = 0; i < read; i++)
            {
                float sum = 0;
                for (var c = 0; c < _channels; c++) sum += _buffer[i * _channels + c];
                buffer[offset + i] = sum * scale;
            }
            return read;
        }
    }
}
