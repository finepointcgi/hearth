using System.Diagnostics;
using Hearth.Core.Models;

namespace Hearth.Core.Services;

/// <summary>Where natural voices stand on this computer, for Settings → Voice.</summary>
/// <param name="Problem">Why they can't be set up here; null when they can.</param>
/// <param name="Installed">The Kokoro container exists.</param>
/// <param name="Running">It's running.</param>
/// <param name="OnGpu">It uses the graphics card.</param>
/// <param name="GpuAvailable">Docker can use an NVIDIA graphics card here.</param>
/// <param name="InUse">Hearth reads aloud with it.</param>
public sealed record NaturalVoicesStatus(string? Problem, bool Installed, bool Running, bool OnGpu, bool GpuAvailable, bool InUse);

/// <summary>
/// Natural-sounding voices on this computer: Kokoro (the Kokoro-FastAPI server) in Docker, set up from Settings → Voice.
/// It uses an NVIDIA graphics card when Docker can, listens only on this computer (127.0.0.1), starts with Docker, and
/// becomes Hearth's text-to-speech server. Nothing is sent anywhere to be spoken.
/// </summary>
public sealed partial class NaturalVoices(CodeSandbox docker, SettingsStore settingsStore, PlatformInfo platform)
{
    public const string Container = "hearth-kokoro";
    public const int Port = 8880;
    public const string GpuImage = "ghcr.io/remsky/kokoro-fastapi-gpu:latest";
    public const string CpuImage = "ghcr.io/remsky/kokoro-fastapi-cpu:latest";
    public const string DefaultVoice = "af_heart";
    public static readonly string Url = $"http://localhost:{Port}";

    private readonly SemaphoreSlim _gate = new(1, 1);

    /// <summary>What setting up or removing is doing now ("Downloading: 5 of 14 parts"), or null.</summary>
    public string? Working { get; private set; }
    public event Action? Changed;

    public async Task<NaturalVoicesStatus> StatusAsync(CancellationToken ct = default)
    {
        var settings = await settingsStore.GetAsync();
        var inUse = Same(settings.Voice.TtsUrl, Url);
        if (!platform.CanRunProcesses) return new("Natural voices are set up from the desktop app.", false, false, false, false, inUse);
        const string license = " Natural voices run in Docker Desktop (free for personal use; check your organization's license for work).";
        if (docker.DockerPath is null) return new("Docker isn't installed." + license, false, false, false, false, inUse);
        // One "docker info" (the slow one) says both whether Docker runs and whether it can use the graphics card.
        var info = docker.DockerAsync(["info", "--format", "{{json .Runtimes}}"], null, TimeSpan.FromSeconds(15), ct);
        var container = docker.DockerAsync(["inspect", "-f", "{{.State.Running}}|{{.Config.Image}}", Container], null, TimeSpan.FromSeconds(15), ct);
        await Task.WhenAll(info, container);
        if (info.Result.ExitCode != 0) return new("Docker isn't running. Start Docker Desktop." + license, false, false, false, false, inUse);
        var gpu = info.Result.Stdout.Contains("\"nvidia\"", StringComparison.Ordinal);
        if (container.Result.ExitCode != 0) return new(null, false, false, false, gpu, inUse);
        var parts = container.Result.Stdout.Trim().Split('|');
        return new(null, true, parts[0] == "true", parts.ElementAtOrDefault(1) == GpuImage, gpu, inUse);
    }

    /// <summary>
    /// Downloads Kokoro if needed, starts it (on the graphics card when <paramref name="gpu"/>), waits until it answers,
    /// and makes it Hearth's voice. Throws with a message for the person when something goes wrong.
    /// </summary>
    public async Task SetUpAsync(bool gpu, CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct)) throw new InvalidOperationException("Natural voices are already being set up.");
        try
        {
            if (!platform.CanRunProcesses) throw new InvalidOperationException("Natural voices are set up from the desktop app.");
            if (await docker.ProblemAsync(ct) is { } problem) throw new InvalidOperationException(problem);
            var image = gpu ? GpuImage : CpuImage;

            if ((await docker.DockerAsync(["image", "inspect", image], null, TimeSpan.FromSeconds(15), ct)).ExitCode != 0)
                await PullAsync(image, ct);

            Set("Starting Kokoro");
            await docker.DockerAsync(["rm", "-f", Container], null, TimeSpan.FromSeconds(60), ct);
            List<string> args = ["run", "-d", "--name", Container, "--restart", "unless-stopped", "-p", $"127.0.0.1:{Port}:8880"];
            if (gpu) args.AddRange(["--gpus", "all"]);
            args.Add(image);
            var run = await docker.DockerAsync(args, null, TimeSpan.FromMinutes(2), ct);
            if (run.ExitCode != 0)
                throw new InvalidOperationException(gpu
                    ? $"Kokoro couldn't start on the graphics card: {Last(run.Stderr)} Try the version without the graphics card."
                    : $"Kokoro couldn't start: {Last(run.Stderr)}");

            Set("Loading the voices (the first start takes a minute)");
            await WaitUntilReadyAsync(ct);

            var settings = await settingsStore.GetAsync();
            settings.Voice.TtsUrl = Url;
            settings.Voice.TtsModel = "kokoro";
            if (!KokoroVoice().IsMatch(settings.Voice.TtsVoice)) settings.Voice.TtsVoice = DefaultVoice;
            await settingsStore.SaveAsync(settings);
        }
        finally
        {
            Set(null);
            _gate.Release();
        }
    }

    /// <summary>Stops and removes Kokoro, and its download when <paramref name="deleteDownload"/>. Hearth goes back to the device's voices.</summary>
    public async Task RemoveAsync(bool deleteDownload, CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct)) throw new InvalidOperationException("Natural voices are being set up.");
        try
        {
            Set("Removing Kokoro");
            await docker.DockerAsync(["rm", "-f", Container], null, TimeSpan.FromSeconds(60), ct);
            if (deleteDownload)
                foreach (var image in new[] { GpuImage, CpuImage })
                    await docker.DockerAsync(["rmi", image], null, TimeSpan.FromMinutes(2), ct);
            var settings = await settingsStore.GetAsync();
            if (Same(settings.Voice.TtsUrl, Url))
            {
                settings.Voice.TtsUrl = null;
                await settingsStore.SaveAsync(settings);
            }
        }
        finally
        {
            Set(null);
            _gate.Release();
        }
    }

    /// <summary>docker pull, reporting how many parts are done as it goes.</summary>
    private async Task PullAsync(string image, CancellationToken ct)
    {
        Set("Downloading Kokoro");
        var psi = new ProcessStartInfo(docker.DockerPath!)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        foreach (var a in new[] { "pull", image }) psi.ArgumentList.Add(a);
        psi.Environment["PATH"] = $"{Path.GetDirectoryName(docker.DockerPath)}{Path.PathSeparator}{Environment.GetEnvironmentVariable("PATH")}";
        using var proc = Process.Start(psi)!;
        var layers = new HashSet<string>();
        var done = new HashSet<string>();
        var errors = proc.StandardError.ReadToEndAsync(ct);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromHours(2));
        try
        {
            while (await proc.StandardOutput.ReadLineAsync(limit.Token) is { } line)
            {
                // "3f4e2a1b9c0d: Pulling fs layer", "...: Pull complete", "...: Already exists"
                var colon = line.IndexOf(": ", StringComparison.Ordinal);
                if (colon is < 8 or > 80) continue;
                var id = line[..colon];
                var what = line[(colon + 2)..];
                if (what.StartsWith("Pulling fs layer") || what.StartsWith("Waiting") || what.StartsWith("Already exists")) layers.Add(id);
                if (what.StartsWith("Pull complete") || what.StartsWith("Already exists")) { layers.Add(id); done.Add(id); }
                if (layers.Count > 0) Set($"Downloading Kokoro: {done.Count} of {layers.Count} parts");
            }
            await proc.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            try { proc.Kill(entireProcessTree: true); } catch { }
            throw ct.IsCancellationRequested ? new OperationCanceledException(ct) : new InvalidOperationException("The download took too long. Try again.");
        }
        if (proc.ExitCode != 0) throw new InvalidOperationException($"Couldn't download Kokoro: {Last(await errors)}");
    }

    /// <summary>Waits until Kokoro lists its voices (it loads its model on the first start).</summary>
    private async Task WaitUntilReadyAsync(CancellationToken ct)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var deadline = DateTime.UtcNow + TimeSpan.FromMinutes(5);
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var res = await http.GetAsync($"{Url}/v1/audio/voices", ct);
                if (res.IsSuccessStatusCode) return;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested) { }
            var state = await docker.DockerAsync(["inspect", "-f", "{{.State.Running}}", Container], null, TimeSpan.FromSeconds(15), ct);
            if (state.Stdout.Trim() != "true")
            {
                var logs = await docker.DockerAsync(["logs", "--tail", "5", Container], null, TimeSpan.FromSeconds(15), ct);
                throw new InvalidOperationException($"Kokoro stopped while starting: {Last(logs.Stderr.Length > 0 ? logs.Stderr : logs.Stdout)}");
            }
            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }
        throw new InvalidOperationException("Kokoro didn't answer within 5 minutes. It may still be loading: try Test voice in a minute.");
    }

    private void Set(string? working)
    {
        Working = working;
        Changed?.Invoke();
    }

    /// <summary>
    /// A Kokoro voice id in words: "bf_emma" → "Emma (British English, female)". The first letter is the language, the
    /// second the gender. Other ids come back as they are.
    /// </summary>
    public static string Describe(string id)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(id, "^[a-z]{2}_[a-z]+(_[a-z]+)*$")) return id;
        var language = id[0] switch
        {
            'a' => "American English", 'b' => "British English", 'e' => "Spanish", 'f' => "French", 'h' => "Hindi",
            'i' => "Italian", 'j' => "Japanese", 'p' => "Brazilian Portuguese", 'z' => "Mandarin Chinese", _ => null,
        };
        var gender = id[1] switch { 'f' => "female", 'm' => "male", _ => null };
        if (language is null || gender is null) return id;
        var name = string.Join(' ', id[3..].Split('_', StringSplitOptions.RemoveEmptyEntries)
            .Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
        return $"{name} ({language}, {gender})";
    }

    private static bool Same(string? a, string b) => a is not null && a.Trim().TrimEnd('/').Equals(b, StringComparison.OrdinalIgnoreCase);
    private static string Last(string s) => s.Trim().Split('\n').LastOrDefault()?.Trim() ?? "";

    /// <summary>Kokoro voice ids look like af_heart, bm_george (language and gender, then the name).</summary>
    [System.Text.RegularExpressions.GeneratedRegex("^[a-z]{2}_[a-z]+$")] private static partial System.Text.RegularExpressions.Regex KokoroVoice();
}
