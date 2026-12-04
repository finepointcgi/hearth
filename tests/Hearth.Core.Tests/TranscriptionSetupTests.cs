using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using Hearth.Core.Services;

namespace Hearth.Core.Tests;

/// <summary>Setting up local transcription: pinned downloads are checked, and archives unpack safely.</summary>
public sealed class TranscriptionSetupTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("hearth-setup-").FullName;

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private sealed class Serve(byte[] body) : HttpMessageHandler
    {
        public string? Url;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Url = request.RequestUri!.ToString();
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) });
        }
    }

    private static PinnedFile Pin(byte[] body) =>
        new("test file", "https://example.test/file.bin", body.Length, Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant());

    [Fact]
    public async Task AMatchingDownloadIsKeptWithProgress()
    {
        var body = RandomNumberGenerator.GetBytes(300_000);
        var serve = new Serve(body);
        var target = Path.Combine(_dir, "sub", "file.bin");
        var steps = new List<string>();
        await TranscriptionDownloads.DownloadAsync(new HttpClient(serve), Pin(body), target, new SyncProgress(steps.Add), default);
        Assert.Equal(body, await File.ReadAllBytesAsync(target));
        Assert.Equal("https://example.test/file.bin", serve.Url);
        Assert.Contains(steps, s => s.EndsWith("100%"));
        Assert.False(File.Exists(target + ".part"));
    }

    [Fact]
    public async Task AChangedDownloadIsThrownAway()
    {
        var body = RandomNumberGenerator.GetBytes(50_000);
        var pin = Pin(body);
        var tampered = (byte[])body.Clone();
        tampered[100] ^= 0xFF;
        var target = Path.Combine(_dir, "file.bin");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TranscriptionDownloads.DownloadAsync(new HttpClient(new Serve(tampered)), pin, target, new SyncProgress(_ => { }), default));
        Assert.Contains("checksum", ex.Message);
        Assert.False(File.Exists(target));
        Assert.False(File.Exists(target + ".part"));

        // Longer than pinned is refused too, without reading it all.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            TranscriptionDownloads.DownloadAsync(new HttpClient(new Serve([.. body, 1, 2, 3])), pin, target, new SyncProgress(_ => { }), default));
        Assert.False(File.Exists(target));
    }

    private string Zip(params (string name, string text)[] entries)
    {
        var path = Path.Combine(_dir, Guid.NewGuid().ToString("N") + ".zip");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, text) in entries)
        {
            using var w = new StreamWriter(zip.CreateEntry(name).Open());
            w.Write(text);
        }
        return path;
    }

    [Fact]
    public void ArchivesUnpackWholeOrJustThePartsKept()
    {
        var whole = Path.Combine(_dir, "whisper.cpp");
        Directory.CreateDirectory(whole);
        File.WriteAllText(Path.Combine(whole, "old.txt"), "replaced");
        TranscriptionDownloads.Unzip(Zip(("Release/whisper-cli.exe", "exe"), ("Release/whisper.dll", "dll")), whole);
        Assert.True(File.Exists(Path.Combine(whole, "Release", "whisper-cli.exe")));
        Assert.True(File.Exists(Path.Combine(whole, "Release", "whisper.dll")));
        Assert.False(File.Exists(Path.Combine(whole, "old.txt")));

        var ffmpeg = Path.Combine(_dir, "ffmpeg");
        TranscriptionDownloads.Unzip(Zip(("ffmpeg-9/bin/ffmpeg.exe", "exe"), ("ffmpeg-9/bin/ffplay.exe", "x"), ("ffmpeg-9/LICENSE", "GPL"), ("ffmpeg-9/doc/x.html", "x")),
            ffmpeg, name => name.EndsWith("/bin/ffmpeg.exe") || name.EndsWith("/LICENSE"));
        Assert.Equal(["LICENSE", "ffmpeg.exe"], Directory.GetFiles(ffmpeg).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void ArchivesCantWriteOutsideTheirFolder()
    {
        var folder = Path.Combine(_dir, "tools", "x");
        Assert.Throws<InvalidDataException>(() => TranscriptionDownloads.Unzip(Zip(("../../evil.exe", "x")), folder));
        Assert.False(File.Exists(Path.Combine(_dir, "evil.exe")));
        Assert.False(Directory.Exists(folder));
        Assert.Throws<InvalidDataException>(() => TranscriptionDownloads.Unzip(Zip(("a/readme.txt", "x")), folder, _ => false)); // nothing kept
    }

    [Fact]
    public void PinsAreExactReleasesFromOfficialSources()
    {
        foreach (var p in new[] { TranscriptionDownloads.WhisperX64, TranscriptionDownloads.WhisperArm64, TranscriptionDownloads.Ffmpeg, TranscriptionDownloads.Model })
        {
            var uri = new Uri(p.Url);
            Assert.Equal("https", uri.Scheme);
            Assert.Contains(uri.Host, new[] { "github.com", "huggingface.co" });
            Assert.DoesNotContain("/latest/", p.Url);
            Assert.DoesNotContain("/resolve/main/", p.Url); // a commit, not a branch that can move
            Assert.Matches("^[0-9a-f]{64}$", p.Sha256);
            Assert.True(p.Bytes > 1_000_000);
        }
    }

    [Fact]
    public void WindowsStartFailuresAreExplained()
    {
        Assert.Contains("Visual C++ Redistributable", AudioTranscriber.ExitProblem("whisper-cli.exe", unchecked((int)0xC0000135), ""));
        Assert.Equal("whisper-cli.exe failed: bad model", AudioTranscriber.ExitProblem("whisper-cli.exe", 1, "loading\nbad model\n"));
        Assert.Equal("ffmpeg.exe failed: exit code 3", AudioTranscriber.ExitProblem("ffmpeg.exe", 3, " "));
    }

    /// <summary>Reports right away (Progress&lt;T&gt; posts to the thread pool, so a test could read it too early).</summary>
    private sealed class SyncProgress(Action<string> report) : IProgress<string>
    {
        public void Report(string value) => report(value);
    }
}
