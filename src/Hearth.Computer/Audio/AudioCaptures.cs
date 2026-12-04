using Hearth.Core.Services.Meetings;

namespace Hearth.Computer.Audio;

public static class AudioCaptures
{
    /// <summary>Meeting recording for this operating system.</summary>
    public static IAudioCapture ForCurrentOs() =>
        OperatingSystem.IsWindows() ? new WindowsAudioCapture()
        : OperatingSystem.IsMacOS() || OperatingSystem.IsLinux() ? new FfmpegAudioCapture()
        : new NoAudioCapture();
}
