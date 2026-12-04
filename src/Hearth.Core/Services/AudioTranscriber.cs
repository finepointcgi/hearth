using System.ComponentModel;
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Hearth.Core.Models;

namespace Hearth.Core.Services;

/// <summary>
/// Voice memos and recordings to text: a speech-to-text server when one is set (Settings → Voice), otherwise
/// whisper.cpp on this computer (private, offline) when it's installed with a model.
/// </summary>
public sealed class AudioTranscriber(SpeechService speech, SettingsStore settingsStore, IAppPaths paths, PlatformInfo platform)
{
    private static readonly string[] AudioExtensions = [".mp3", ".m4a", ".wav", ".ogg", ".oga", ".opus", ".webm", ".flac", ".aac", ".amr", ".caf"];

    public static bool IsAudio(string fileName, string? mime = null) =>
        mime?.StartsWith("audio/") == true || AudioExtensions.Contains(Path.GetExtension(fileName).ToLowerInvariant());

    /// <summary>Where downloaded whisper.cpp models live.</summary>
    public string ModelFolder => Path.Combine(paths.DataDirectory, "models", "whisper");

    /// <summary>Where Windows setup puts whisper.cpp and ffmpeg (Hearth's own folder: nothing is installed system-wide).</summary>
    public string ToolsFolder => Path.Combine(paths.DataDirectory, "tools");

    /// <summary>The recommended local model: English, small and fast (about 148 MB).</summary>
    public const string DefaultModel = "ggml-base.en.bin";

    /// <summary>A program on the PATH or in the usual Homebrew/system folders (with ".exe" on Windows).</summary>
    private static string? Find(string exe)
    {
        var names = OperatingSystem.IsWindows() ? new[] { exe + ".exe", exe } : [exe];
        return new[] { "/opt/homebrew/bin", "/usr/local/bin", "/usr/bin" }
            .Concat((Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
            .Where(d => d.Length > 0)
            .SelectMany(d => names.Select(n => Path.Combine(d, n))).FirstOrDefault(File.Exists);
    }

    /// <summary>A program set up by Hearth (Windows) or found on this computer.</summary>
    private string? FindTool(string exe)
    {
        if (OperatingSystem.IsWindows() && Directory.Exists(ToolsFolder))
        {
            var own = Directory.EnumerateFiles(ToolsFolder, exe + ".exe", SearchOption.AllDirectories)
                .FirstOrDefault(f => !f.Contains(".new" + Path.DirectorySeparatorChar, StringComparison.Ordinal));
            if (own is not null) return own;
        }
        return Find(exe);
    }

    private string? LocalModel() => Directory.Exists(ModelFolder) ? Directory.EnumerateFiles(ModelFolder, "ggml-*.bin").OrderBy(f => f).FirstOrDefault() : null;

    /// <summary>
    /// How audio would be transcribed here, or why it can't be. <paramref name="wavOnly"/>: only 16 kHz mono WAV will be
    /// sent (meeting recordings), which whisper.cpp reads without ffmpeg.
    /// </summary>
    public async Task<(bool ready, string how)> StatusAsync(bool wavOnly = false)
    {
        var s = await settingsStore.GetAsync();
        if (!string.IsNullOrWhiteSpace(s.Voice.SttUrl)) return (true, $"speech-to-text server {s.Voice.SttUrl}");
        if (!platform.CanRunProcesses) return (false, "set a speech-to-text server in Settings → Voice");
        var cli = FindTool("whisper-cli");
        var model = LocalModel();
        if (cli is not null && model is not null && (wavOnly || FindTool("ffmpeg") is not null)) return (true, $"whisper.cpp on this computer ({Path.GetFileName(model)})");
        return (false, cli is null ? "click Set up local transcription in Settings → Voice, or set a speech-to-text server there"
            : model is null ? "download a whisper model (Settings → Voice → Set up local transcription)"
            : "ffmpeg is needed for this kind of audio (Settings → Voice → Set up local transcription)");
    }

    public async Task<string> TranscribeAsync(byte[] audio, string fileName, string mime, CancellationToken ct)
    {
        var s = await settingsStore.GetAsync();
        if (!string.IsNullOrWhiteSpace(s.Voice.SttUrl)) return await speech.TranscribeAsync(s.Voice, audio, mime, ct);
        // whisper.cpp wants 16 kHz mono WAV: meeting recordings already are, anything else goes through ffmpeg.
        var speechReady = Meetings.WavFile.ReadFormat(audio) is { IsSpeechReady: true };
        var (ready, how) = await StatusAsync(wavOnly: speechReady);
        if (!ready) throw new InvalidOperationException($"I can't transcribe audio yet: {how}.");

        var dir = Directory.CreateTempSubdirectory("hearth-audio-").FullName;
        try
        {
            var input = Path.Combine(dir, "in" + (Path.GetExtension(fileName) is { Length: > 1 } e ? e : ".audio"));
            var wav = Path.Combine(dir, "in.wav");
            if (speechReady) await File.WriteAllBytesAsync(wav, audio, ct);
            else
            {
                await File.WriteAllBytesAsync(input, audio, ct);
                await RunAsync(FindTool("ffmpeg")!, ["-hide_banner", "-loglevel", "error", "-y", "-i", input, "-ar", "16000", "-ac", "1", wav], ct);
            }
            return await WhisperAsync(wav, s.Voice.Language, ct);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    private async Task<string> WhisperAsync(string wav, string language, CancellationToken ct)
    {
        var lang = language.Split('-')[0];
        var model = LocalModel() ?? throw new InvalidOperationException("No whisper model is downloaded.");
        var text = await RunAsync(FindTool("whisper-cli") ?? throw new InvalidOperationException("whisper.cpp isn't set up."),
            ["-m", model, "-f", wav, "-nt", "-np", "-l", Path.GetFileName(model).Contains(".en.") ? "en" : lang.Length == 2 ? lang : "auto"], ct);
        return string.Join(' ', text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)).Trim();
    }

    private static async Task<string> RunAsync(string exe, IEnumerable<string> args, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
            // whisper.cpp writes UTF-8; Windows would otherwise read it in the console's code page and garble accents.
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        Process p;
        try { p = Process.Start(psi) ?? throw new InvalidOperationException($"Couldn't start {Path.GetFileName(exe)}."); }
        catch (Win32Exception ex) when (OperatingSystem.IsWindows())
        {
            throw new InvalidOperationException($"Windows wouldn't start {Path.GetFileName(exe)} ({ex.Message}). If your organization " +
                "only allows approved programs, ask IT to allow it, or set a speech-to-text server in Settings → Voice instead.");
        }
        using (p)
        {
            var stdout = p.StandardOutput.ReadToEndAsync(ct);
            var stderr = p.StandardError.ReadToEndAsync(ct);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(10));
            try { await p.WaitForExitAsync(timeout.Token); }
            catch (OperationCanceledException) { try { p.Kill(true); } catch { } throw; }
            if (p.ExitCode != 0) throw new InvalidOperationException(ExitProblem(Path.GetFileName(exe), p.ExitCode, await stderr));
            return await stdout;
        }
    }

    /// <summary>What a failed run means, in words: Windows reports a missing runtime as a bare exit code.</summary>
    public static string ExitProblem(string program, int exitCode, string stderr) => unchecked((uint)exitCode) switch
    {
        0xC0000135 => $"{program} couldn't start because the Microsoft Visual C++ Redistributable is missing. Install it from " +
                      "https://aka.ms/vs/17/release/vc_redist.x64.exe (or ask IT), then try again.",
        0xC000007B => $"{program} couldn't start: a file it needs is for a different kind of processor. Set it up again.",
        _ => $"{program} failed: " + (stderr.Trim().Split('\n').LastOrDefault()?.Trim() is { Length: > 0 } last ? last : $"exit code {exitCode}"),
    };

    /// <summary>
    /// Sets up local transcription. On Windows it downloads whisper.cpp and ffmpeg from their official GitHub releases into
    /// Hearth's data folder (no admin rights, nothing installed system-wide); on a Mac it installs whisper.cpp with
    /// Homebrew. Then it downloads the speech model, checks every download against its pinned SHA-256, and makes sure a
    /// short test transcription runs. Run only when the user asks (Settings → Voice).
    /// </summary>
    public async Task<string> SetUpLocalAsync(IHttpClientFactory http, IProgress<string> progress, CancellationToken ct)
    {
        if (!platform.CanUseComputer) throw new InvalidOperationException("This Hearth can't install programs for this account; set a speech-to-text server instead.");
        var client = http.CreateClient(Llm.LlmClientFactory.HttpClientName);
        if (OperatingSystem.IsWindows())
        {
            var needed = (FindTool("whisper-cli") is null ? 20_000_000L : 0) + (FindTool("ffmpeg") is null ? 230_000_000L : 0)
                         + (LocalModel() is null ? TranscriptionDownloads.Model.Bytes : 0);
            if (needed > 0 && FreeSpace(paths.DataDirectory) is { } free && free < needed + 200_000_000)
                throw new InvalidOperationException($"Setting up needs about {needed / 1_000_000 + 200} MB free on the drive with Hearth's data; there's {free / 1_000_000} MB.");
            if (FindTool("whisper-cli") is null)
                await InstallZipAsync(client, RuntimeInformation.OSArchitecture == Architecture.Arm64 ? TranscriptionDownloads.WhisperArm64 : TranscriptionDownloads.WhisperX64,
                    Path.Combine(ToolsFolder, "whisper.cpp"), keep: null, progress, ct);
            if (FindTool("ffmpeg") is null)
                await InstallZipAsync(client, TranscriptionDownloads.Ffmpeg, Path.Combine(ToolsFolder, "ffmpeg"),
                    keep: name => name.EndsWith("/bin/ffmpeg.exe", StringComparison.OrdinalIgnoreCase) || name.EndsWith("/LICENSE", StringComparison.OrdinalIgnoreCase),
                    progress, ct);
        }
        else
        {
            if (FindTool("ffmpeg") is null)
                throw new InvalidOperationException(OperatingSystem.IsMacOS() ? "ffmpeg is needed: install it with Homebrew (brew install ffmpeg)."
                    : "ffmpeg is needed: install it with your package manager (e.g. sudo apt install ffmpeg).");
            if (FindTool("whisper-cli") is null)
            {
                var brew = Find("brew") ?? throw new InvalidOperationException(OperatingSystem.IsMacOS()
                    ? "Install Homebrew first (brew.sh), or install whisper.cpp yourself."
                    : "Install whisper.cpp so whisper-cli is on the PATH (github.com/ggml-org/whisper.cpp), or set a speech-to-text server.");
                progress.Report("Installing whisper.cpp with Homebrew…");
                await RunAsync(brew, ["install", "whisper-cpp"], ct);
            }
        }
        if (LocalModel() is null)
            await TranscriptionDownloads.DownloadAsync(client, TranscriptionDownloads.Model, Path.Combine(ModelFolder, DefaultModel), progress, ct);

        progress.Report("Checking that it works…");
        var test = Path.Combine(Directory.CreateTempSubdirectory("hearth-audio-").FullName, "test.wav");
        try
        {
            await File.WriteAllBytesAsync(test, [.. Meetings.WavFile.Header(Meetings.AudioFiles.SampleRate, 1, 16, Meetings.AudioFiles.SampleRate * 2),
                .. new byte[Meetings.AudioFiles.SampleRate * 2]], ct);
            await WhisperAsync(test, "en", ct);
        }
        finally { try { Directory.Delete(Path.GetDirectoryName(test)!, true); } catch { } }
        return (await StatusAsync()).how;
    }

    /// <summary>Downloads and checks a pinned zip, then unpacks it (or just the entries <paramref name="keep"/> picks) into <paramref name="folder"/>.</summary>
    private async Task InstallZipAsync(HttpClient client, PinnedFile file, string folder, Func<string, bool>? keep, IProgress<string> progress, CancellationToken ct)
    {
        var zip = Path.Combine(ToolsFolder, "downloads", Path.GetFileName(new Uri(file.Url).LocalPath));
        try
        {
            await TranscriptionDownloads.DownloadAsync(client, file, zip, progress, ct);
            progress.Report($"Unpacking {file.Label}…");
            await Task.Run(() => TranscriptionDownloads.Unzip(zip, folder, keep), ct);
        }
        finally { try { File.Delete(zip); } catch { } }
    }

    private static long? FreeSpace(string path)
    {
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace; }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException) { return null; }
    }
}

/// <summary>A file fetched to set up local transcription: one exact release, checked against its published SHA-256.</summary>
public sealed record PinnedFile(string Label, string Url, long Bytes, string Sha256);

/// <summary>
/// What local transcription downloads, pinned to exact releases so what runs on this computer is what was checked. To
/// move to a newer release, update the URL, size and SHA-256 together (GitHub shows an asset's SHA-256 on its release
/// page; Hugging Face shows a file's on its page).
/// </summary>
public static class TranscriptionDownloads
{
    /// <summary>whisper.cpp build b5454 (release v1.9.5): the official Windows CPU build for x64.</summary>
    public static readonly PinnedFile WhisperX64 = new("whisper.cpp",
        "https://github.com/ggml-org/whisper.cpp/releases/download/b5454/whisper-bin-x64.zip", 8_928_640,
        "6ba69e3482d7826214f90a6a9c84ca07782aec1e1d0c6a7c30c994fd5d816ccb");

    /// <summary>whisper.cpp build b5454 (release v1.9.5): the official Windows CPU build for Arm64.</summary>
    public static readonly PinnedFile WhisperArm64 = new("whisper.cpp",
        "https://github.com/ggml-org/whisper.cpp/releases/download/b5454/whisper-bin-win-cpu-arm64.zip", 4_371_193,
        "28c37e7b598c3d9bbfef94f3bd67f2ee6f12b7c86f3da5edcf5e4308d615ff6d");

    /// <summary>ffmpeg 9.0.2 "essentials" for Windows x64 (gyan.dev's build, from its GitHub mirror; runs on Arm64 too).</summary>
    public static readonly PinnedFile Ffmpeg = new("ffmpeg",
        "https://github.com/GyanD/codexffmpeg/releases/download/9.0.2/ffmpeg-9.0.2-essentials_build.zip", 114_768_076,
        "60f467265b1e312373dbcd92200c2618a74850f98d3d078e94296bb3fa2047ba");

    /// <summary>The English base speech model, pinned to a commit of the whisper.cpp model repository.</summary>
    public static readonly PinnedFile Model = new("the speech model",
        "https://huggingface.co/ggerganov/whisper.cpp/resolve/5359861c739e955e79d9a303bcbc70fb988958b1/ggml-base.en.bin", 147_964_211,
        "a03779c86df3323075f5e796cb2ce5029f00ec8869eee3fdfb897afe36c6d002");

    /// <summary>
    /// Downloads <paramref name="file"/> to <paramref name="target"/>, reporting progress, and keeps it only when its size
    /// and SHA-256 match the pinned ones.
    /// </summary>
    public static async Task DownloadAsync(HttpClient http, PinnedFile file, string target, IProgress<string> progress, CancellationToken ct)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        var part = target + ".part";
        try
        {
            using var res = await http.GetAsync(file.Url, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!res.IsSuccessStatusCode)
                throw new InvalidOperationException($"Couldn't download {file.Label} ({(int)res.StatusCode} {res.ReasonPhrase}). Check the internet connection and try again.");
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long done = 0;
            var shown = -1;
            await using (var input = await res.Content.ReadAsStreamAsync(ct))
            await using (var output = File.Create(part))
            {
                var buffer = new byte[81920];
                int n;
                while ((n = await input.ReadAsync(buffer, ct)) > 0)
                {
                    done += n;
                    if (done > file.Bytes) throw Mismatch(file);
                    hash.AppendData(buffer, 0, n);
                    await output.WriteAsync(buffer.AsMemory(0, n), ct);
                    var percent = (int)(done * 100 / file.Bytes);
                    if (percent / 5 != shown / 5)
                    {
                        shown = percent;
                        progress.Report($"Downloading {file.Label} ({file.Bytes / 1_000_000} MB)… {percent}%");
                    }
                }
            }
            if (done != file.Bytes || Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant() != file.Sha256) throw Mismatch(file);
            File.Move(part, target, overwrite: true);
        }
        finally { try { File.Delete(part); } catch { } }
    }

    private static InvalidOperationException Mismatch(PinnedFile file) =>
        new($"The {file.Label} download didn't match its published checksum, so it wasn't used. Try again; if it keeps happening, " +
            "something between this computer and the internet is changing downloads (ask IT), or set a speech-to-text server instead.");

    /// <summary>
    /// Unpacks a zip into <paramref name="folder"/>, replacing what's there. With <paramref name="keep"/>, only the entries it
    /// picks, each straight into the folder. Entries that would land outside the folder are refused.
    /// </summary>
    public static void Unzip(string zip, string folder, Func<string, bool>? keep = null)
    {
        var staging = folder + ".new";
        if (Directory.Exists(staging)) Directory.Delete(staging, true);
        var root = Path.GetFullPath(staging) + Path.DirectorySeparatorChar;
        using (var archive = ZipFile.OpenRead(zip))
        {
            foreach (var entry in archive.Entries)
            {
                var name = entry.FullName.Replace('\\', '/');
                if (name.EndsWith('/') || (keep is not null && !keep(name))) continue;
                var dest = Path.GetFullPath(Path.Combine(staging, keep is null ? name : entry.Name));
                if (!dest.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException($"The archive has an unsafe path: {entry.FullName}");
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                entry.ExtractToFile(dest, overwrite: true);
            }
        }
        if (!Directory.Exists(staging) || !Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories).Any())
            throw new InvalidDataException($"{Path.GetFileName(zip)} had nothing to unpack.");
        Retry(() => { if (Directory.Exists(folder)) Directory.Delete(folder, true); });
        Retry(() => Directory.Move(staging, folder));
    }

    /// <summary>
    /// Windows briefly locks programs that were just unpacked while antivirus scans them, so moving or deleting their folder
    /// can be refused for a moment: try again for a few seconds before giving up.
    /// </summary>
    private static void Retry(Action action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { action(); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 12)
            {
                Thread.Sleep(100 * attempt);
            }
        }
    }
}
