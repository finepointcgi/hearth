namespace Hearth.Core.Services.Meetings;

/// <summary>
/// Records this computer's audio for meeting notes: what it plays (the other people in a call) and, optionally, the
/// microphone (you). Implemented per operating system by the desktop and web hosts.
/// </summary>
public interface IAudioCapture
{
    /// <summary>Null when recording works here; otherwise what's missing, in words for the person reading.</summary>
    string? Problem();

    /// <summary>Starts recording into <paramref name="folder"/>.</summary>
    Task<IAudioRecording> StartAsync(string folder, bool microphone, CancellationToken ct);

    /// <summary>
    /// After a crash or power loss: turns whatever a recording left in <paramref name="folder"/> into
    /// <see cref="AudioFiles.Mixed"/>. Returns false when there's nothing usable.
    /// </summary>
    Task<bool> RecoverAsync(string folder, CancellationToken ct);
}

/// <summary>A recording in progress.</summary>
public interface IAudioRecording
{
    /// <summary>Whether the microphone is being recorded too (it may be off, or there may be none).</summary>
    bool Microphone { get; }
    /// <summary>What's being recorded, e.g. "Speakers (Realtek) and Microphone (USB headset)".</summary>
    string Sources { get; }
    /// <summary>How loud it is right now, 0 to 1 (null when this platform can't tell).</summary>
    double? Level { get; }
    /// <summary>Set when recording stopped working part way (a device was unplugged…).</summary>
    string? Error { get; }
    /// <summary>Stops and writes <see cref="AudioFiles.Mixed"/> (16 kHz mono PCM WAV) in the recording's folder.</summary>
    Task StopAsync(CancellationToken ct);
}

public static class AudioFiles
{
    /// <summary>The finished recording: 16 kHz, mono, 16-bit PCM, what speech recognition wants.</summary>
    public const string Mixed = "meeting.wav";
    public const int SampleRate = 16000;
}

/// <summary>Where this host can't record (phones, Docker, a web server without local access).</summary>
public sealed class NoAudioCapture : IAudioCapture
{
    public string? Problem() =>
        "Recording this computer's audio needs the Hearth desktop app, or the web host running on this computer with local access.";

    public Task<IAudioRecording> StartAsync(string folder, bool microphone, CancellationToken ct) =>
        throw new InvalidOperationException(Problem());

    public Task<bool> RecoverAsync(string folder, CancellationToken ct) => Task.FromResult(false);
}
