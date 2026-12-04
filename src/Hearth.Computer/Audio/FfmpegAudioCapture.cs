using System.Diagnostics;
using System.Text.RegularExpressions;
using Hearth.Core.Services.Meetings;

namespace Hearth.Computer.Audio;

/// <summary>
/// macOS and Linux: one ffmpeg per source, each writing 16 kHz mono. Linux records the default output's PulseAudio /
/// PipeWire monitor and the default input. macOS can't record what it plays without a loopback device: with one
/// installed (BlackHole, Loopback…) it's recorded alongside the microphone; without one only the microphone is.
/// </summary>
internal sealed partial class FfmpegAudioCapture : IAudioCapture
{
    private static readonly string[] LoopbackNames = ["blackhole", "loopback", "soundflower", "background music", "vb-cable"];

    public string? Problem()
    {
        if (Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") == "true")
            return "Recording isn't available inside Docker: there's no sound card. Run Hearth on the computer that joins the meeting.";
        if (Find("ffmpeg") is null)
            return OperatingSystem.IsMacOS() ? "Install ffmpeg to record meetings (brew install ffmpeg)."
                : "Install ffmpeg to record meetings (e.g. sudo apt install ffmpeg pulseaudio-utils).";
        return null;
    }

    public async Task<IAudioRecording> StartAsync(string folder, bool microphone, CancellationToken ct)
    {
        var ffmpeg = Find("ffmpeg") ?? throw new InvalidOperationException(Problem());
        var sources = OperatingSystem.IsMacOS() ? await MacSourcesAsync(ffmpeg, microphone, ct) : await LinuxSourcesAsync(microphone, ct);
        if (sources.Count == 0) throw new InvalidOperationException("No audio device to record from was found.");
        var processes = new List<Process>();
        var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();
        try
        {
            for (var i = 0; i < sources.Count; i++)
            {
                var psi = new ProcessStartInfo(ffmpeg)
                {
                    RedirectStandardInput = true, RedirectStandardError = true, RedirectStandardOutput = true,
                    UseShellExecute = false, CreateNoWindow = true,
                };
                foreach (var a in (string[])["-hide_banner", "-loglevel", "error", .. sources[i].Input,
                             "-ac", "1", "-ar", AudioFiles.SampleRate.ToString(), "-c:a", "pcm_s16le", "-y", Path.Combine(folder, $"track-{i}.wav")])
                    psi.ArgumentList.Add(a);
                var p = Process.Start(psi) ?? throw new InvalidOperationException("Couldn't start ffmpeg.");
                // Read both outputs as they come so ffmpeg never waits on a full pipe.
                p.OutputDataReceived += (_, _) => { };
                p.ErrorDataReceived += (_, e) => { if (e.Data is { Length: > 0 } line) errors.Enqueue(line); };
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                processes.Add(p);
            }
            // A device that can't be opened makes ffmpeg quit at once: say so now rather than after the meeting.
            await Task.Delay(700, ct);
            if (processes.Any(p => p.HasExited))
                throw new InvalidOperationException("Couldn't open the audio device: " + (errors.LastOrDefault() ?? "ffmpeg stopped."));
        }
        catch
        {
            foreach (var p in processes) { try { if (!p.HasExited) p.Kill(true); } catch { } p.Dispose(); }
            throw;
        }
        var withMic = sources.Any(s => s.IsMicrophone);
        var names = string.Join(" and ", sources.Select(s => s.Name));
        if (OperatingSystem.IsMacOS() && sources.All(s => s.IsMicrophone))
            names += " only (install a loopback device such as BlackHole to record the other people in a call)";
        return new FfmpegRecording(folder, processes, withMic, names);
    }

    public Task<bool> RecoverAsync(string folder, CancellationToken ct) => Task.Run(() => WavFile.FinishRecording(folder), ct);

    private sealed record Source(string Name, string[] Input, bool IsMicrophone);

    private static async Task<List<Source>> LinuxSourcesAsync(bool microphone, CancellationToken ct)
    {
        // The monitor of the default output is what the computer plays; "default" is the default input.
        var monitor = "@DEFAULT_MONITOR@";
        if (Find("pactl") is { } pactl)
        {
            var (code, output) = await RunAsync(pactl, ["get-default-sink"], ct);
            if (code == 0 && output.Trim() is { Length: > 0 } sink && !sink.Contains(' ')) monitor = sink + ".monitor";
        }
        var list = new List<Source> { new("Speakers (default output)", ["-f", "pulse", "-i", monitor], false) };
        if (microphone) list.Add(new("Microphone (default input)", ["-f", "pulse", "-i", "default"], true));
        return list;
    }

    private static async Task<List<Source>> MacSourcesAsync(string ffmpeg, bool microphone, CancellationToken ct)
    {
        var (_, output) = await RunAsync(ffmpeg, ["-hide_banner", "-f", "avfoundation", "-list_devices", "true", "-i", ""], ct);
        var devices = new List<(int index, string name)>();
        var inAudio = false;
        foreach (var line in output.Split('\n'))
        {
            if (line.Contains("audio devices:", StringComparison.OrdinalIgnoreCase)) { inAudio = true; continue; }
            if (line.Contains("video devices:", StringComparison.OrdinalIgnoreCase)) { inAudio = false; continue; }
            if (inAudio && Device().Match(line) is { Success: true } m) devices.Add((int.Parse(m.Groups[1].Value), m.Groups[2].Value.Trim()));
        }
        bool IsLoopback(string name) => LoopbackNames.Any(n => name.Contains(n, StringComparison.OrdinalIgnoreCase));
        var list = new List<Source>();
        if (devices.FirstOrDefault(d => IsLoopback(d.name)) is { name: not null } loop)
            list.Add(new(loop.name, ["-f", "avfoundation", "-i", $":{loop.index}"], false));
        if ((microphone || list.Count == 0) && devices.FirstOrDefault(d => !IsLoopback(d.name)) is { name: not null } mic)
            list.Add(new(mic.name, ["-f", "avfoundation", "-i", $":{mic.index}"], true));
        return list;
    }

    internal static string? Find(string exe) =>
        new[] { "/opt/homebrew/bin", "/usr/local/bin", "/usr/bin", "/bin" }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            .Where(d => d.Length > 0).Select(d => Path.Combine(d, exe)).FirstOrDefault(File.Exists);

    private static async Task<(int code, string output)> RunAsync(string exe, string[] args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var o = p.StandardOutput.ReadToEndAsync(ct);
        var e = p.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try { await p.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw; }
        return (p.ExitCode, await o + await e);
    }

    [GeneratedRegex(@"\]\s*\[(\d+)\]\s*(.+)$")] private static partial Regex Device();
}

internal sealed class FfmpegRecording(string folder, List<Process> processes, bool microphone, string sources) : IAudioRecording
{
    public bool Microphone => microphone;
    public string Sources => sources;
    public double? Level => null;
    public string? Error => processes.Any(p => p.HasExited) ? "Recording of one of the audio sources stopped early." : null;

    public async Task StopAsync(CancellationToken ct)
    {
        foreach (var p in processes)
        {
            // "q" ends ffmpeg cleanly, so it finishes the file.
            try { if (!p.HasExited) { await p.StandardInput.WriteAsync("q"); await p.StandardInput.FlushAsync(ct); } }
            catch (IOException) { }
        }
        foreach (var p in processes)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(TimeSpan.FromSeconds(8));
            try { await p.WaitForExitAsync(wait.Token); }
            catch (OperationCanceledException) { try { p.Kill(true); } catch { } }
            p.Dispose();
        }
        await Task.Run(() =>
        {
            if (!WavFile.FinishRecording(folder)) throw new InvalidOperationException("Nothing was recorded.");
        }, ct);
    }
}
