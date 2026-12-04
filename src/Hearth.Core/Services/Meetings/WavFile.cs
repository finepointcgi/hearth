using System.Buffers.Binary;

namespace Hearth.Core.Services.Meetings;

/// <summary>The format of a WAV file and where its samples are.</summary>
public sealed record WavFormat(int AudioFormat, int Channels, int SampleRate, int BitsPerSample, long DataOffset, long DataLength)
{
    public int BlockAlign => Math.Max(1, Channels * BitsPerSample / 8);
    public TimeSpan Duration => TimeSpan.FromSeconds(DataLength / (double)(BlockAlign * Math.Max(1, SampleRate)));
    /// <summary>Plain 16-bit PCM, mono, at the rate speech recognition wants.</summary>
    public bool IsSpeechReady => AudioFormat == 1 && Channels == 1 && BitsPerSample == 16 && SampleRate == AudioFiles.SampleRate;
}

/// <summary>A slice of a recording, as a WAV file of its own.</summary>
public sealed record WavChunk(TimeSpan Start, TimeSpan Length, byte[] Wav, double Rms);

/// <summary>
/// Small WAV helpers for meeting recordings: read the format, fix the sizes a recording left wrong when it was cut off,
/// and split a long recording into pieces for speech recognition.
/// </summary>
public static class WavFile
{
    /// <summary>Below this loudness (RMS, 0–1) a piece is treated as silence and not sent for transcription.</summary>
    public const double Silence = 0.0025;

    public static WavFormat? ReadFormat(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return ReadFormat(fs);
    }

    public static WavFormat? ReadFormat(byte[] bytes)
    {
        using var ms = new MemoryStream(bytes, writable: false);
        return ReadFormat(ms);
    }

    /// <summary>
    /// Walks the RIFF chunks to "fmt " and "data". A data size that's missing or runs past the end (a recording cut off
    /// before its header was finished) is taken as "to the end of the file".
    /// </summary>
    public static WavFormat? ReadFormat(Stream s)
    {
        var head = new byte[12];
        if (s.Read(head, 0, 12) < 12 || !Tag(head, 0, "RIFF") || !Tag(head, 8, "WAVE")) return null;
        int format = 0, channels = 0, rate = 0, bits = 0;
        var chunk = new byte[8];
        while (s.Read(chunk, 0, 8) == 8)
        {
            var size = BinaryPrimitives.ReadUInt32LittleEndian(chunk.AsSpan(4));
            if (Tag(chunk, 0, "fmt "))
            {
                var fmt = new byte[Math.Min(size, 64u)];
                if (s.Read(fmt, 0, fmt.Length) < Math.Min(16, fmt.Length)) return null;
                format = BinaryPrimitives.ReadUInt16LittleEndian(fmt);
                channels = BinaryPrimitives.ReadUInt16LittleEndian(fmt.AsSpan(2));
                rate = BinaryPrimitives.ReadInt32LittleEndian(fmt.AsSpan(4));
                bits = BinaryPrimitives.ReadUInt16LittleEndian(fmt.AsSpan(14));
                // WAVE_FORMAT_EXTENSIBLE: the real format is the first two bytes of the sub-format GUID.
                if (format == 0xFFFE && fmt.Length >= 26) format = BinaryPrimitives.ReadUInt16LittleEndian(fmt.AsSpan(24));
                s.Position += size - fmt.Length + (size & 1);
            }
            else if (Tag(chunk, 0, "data"))
            {
                if (channels == 0) return null;
                var offset = s.Position;
                var rest = s.Length - offset;
                var length = size == 0 || size > rest ? rest : size;
                length -= length % Math.Max(1, channels * bits / 8);
                return new WavFormat(format, channels, rate, bits, offset, length);
            }
            else s.Position += size + (size & 1);
        }
        return null;
    }

    /// <summary>
    /// Sets the RIFF and data sizes from the file's real length, so a recording that was cut off (crash, power loss) opens
    /// like a finished one. Returns false when it isn't a WAV file.
    /// </summary>
    public static bool Repair(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        var f = ReadFormat(fs);
        if (f is null) return false;
        var buf = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(buf, (uint)Math.Min(uint.MaxValue, f.DataOffset + f.DataLength - 8));
        fs.Position = 4;
        fs.Write(buf);
        BinaryPrimitives.WriteUInt32LittleEndian(buf, (uint)Math.Min(uint.MaxValue, f.DataLength));
        fs.Position = f.DataOffset - 4;
        fs.Write(buf);
        return true;
    }

    /// <summary>A standard 44-byte header for PCM audio.</summary>
    public static byte[] Header(int sampleRate, int channels, int bitsPerSample, long dataLength)
    {
        var h = new byte[44];
        var blockAlign = channels * bitsPerSample / 8;
        "RIFF"u8.CopyTo(h);
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(4), (uint)(36 + dataLength));
        "WAVE"u8.CopyTo(h.AsSpan(8));
        "fmt "u8.CopyTo(h.AsSpan(12));
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(16), 16);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(20), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(22), (ushort)channels);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(24), sampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(h.AsSpan(28), sampleRate * blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(32), (ushort)blockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(h.AsSpan(34), (ushort)bitsPerSample);
        "data"u8.CopyTo(h.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(h.AsSpan(40), (uint)dataLength);
        return h;
    }

    /// <summary>
    /// Splits a 16-bit PCM recording into pieces of <paramref name="length"/> (the last may be shorter), each a WAV file of
    /// its own with its loudness, read one at a time so a long meeting never sits in memory whole.
    /// </summary>
    public static IEnumerable<WavChunk> Split(string path, TimeSpan length)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var f = ReadFormat(fs) ?? throw new InvalidDataException("That isn't a WAV recording.");
        if (f.AudioFormat != 1 || f.BitsPerSample != 16) throw new InvalidDataException("Only 16-bit PCM recordings can be split.");
        var bytesPerChunk = (long)(length.TotalSeconds * f.SampleRate) * f.BlockAlign;
        fs.Position = f.DataOffset;
        for (long done = 0; done < f.DataLength;)
        {
            var n = (int)Math.Min(bytesPerChunk, f.DataLength - done);
            var wav = new byte[44 + n];
            Header(f.SampleRate, f.Channels, 16, n).CopyTo(wav, 0);
            var read = 0;
            while (read < n && fs.Read(wav, 44 + read, n - read) is var r and > 0) read += r;
            var start = TimeSpan.FromSeconds(done / (double)(f.BlockAlign * f.SampleRate));
            yield return new WavChunk(start, TimeSpan.FromSeconds(n / (double)(f.BlockAlign * f.SampleRate)), wav, Rms(wav.AsSpan(44, read)));
            done += n;
        }
    }

    /// <summary>The file name pattern capture uses for each source while recording (speakers, microphone…).</summary>
    public const string TrackPattern = "track-*.wav";

    /// <summary>
    /// Mixes 16-bit mono recordings at the same rate (one per source) into one, as long as the longest. Samples are added
    /// and clipped, so two people talking at once both stay audible.
    /// </summary>
    public static void Mix(IReadOnlyList<string> inputs, string output)
    {
        var sources = new List<(FileStream fs, WavFormat f)>();
        try
        {
            foreach (var path in inputs)
            {
                var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var f = ReadFormat(fs);
                if (f is null || f.DataLength == 0) { fs.Dispose(); continue; }
                if (f.AudioFormat != 1 || f.BitsPerSample != 16 || f.Channels != 1) { fs.Dispose(); throw new InvalidDataException($"{Path.GetFileName(path)} isn't 16-bit mono PCM."); }
                if (sources.Count > 0 && f.SampleRate != sources[0].f.SampleRate) { fs.Dispose(); throw new InvalidDataException("The tracks have different sample rates."); }
                fs.Position = f.DataOffset;
                sources.Add((fs, f));
            }
            if (sources.Count == 0) throw new InvalidDataException("There's no audio to mix.");
            var length = sources.Max(s => s.f.DataLength);
            using var target = new FileStream(output, FileMode.Create, FileAccess.Write, FileShare.None);
            target.Write(Header(sources[0].f.SampleRate, 1, 16, length));
            const int Block = 64 * 1024;
            var sum = new int[Block / 2];
            var buf = new byte[Block];
            var outBuf = new byte[Block];
            for (long done = 0; done < length; done += Block)
            {
                var n = (int)Math.Min(Block, length - done);
                Array.Clear(sum);
                foreach (var (fs, f) in sources)
                {
                    var left = (int)Math.Max(0, Math.Min(n, f.DataLength - done));
                    var read = 0;
                    while (read < left && fs.Read(buf, read, left - read) is var r and > 0) read += r;
                    for (var i = 0; i + 1 < read; i += 2) sum[i / 2] += BinaryPrimitives.ReadInt16LittleEndian(buf.AsSpan(i));
                }
                for (var i = 0; i < n / 2; i++)
                    BinaryPrimitives.WriteInt16LittleEndian(outBuf.AsSpan(i * 2), (short)Math.Clamp(sum[i], short.MinValue, short.MaxValue));
                target.Write(outBuf, 0, n);
            }
        }
        finally { foreach (var (fs, _) in sources) fs.Dispose(); }
    }

    /// <summary>
    /// Turns what a recording left in <paramref name="folder"/> into <see cref="AudioFiles.Mixed"/>: fixes headers left
    /// unfinished by a crash, then mixes the per-source tracks (and deletes them). False when there's no audio.
    /// </summary>
    public static bool FinishRecording(string folder)
    {
        var mixed = Path.Combine(folder, AudioFiles.Mixed);
        if (File.Exists(mixed)) return Repair(mixed);
        var tracks = Directory.Exists(folder) ? Directory.GetFiles(folder, TrackPattern).Order().ToList() : [];
        tracks = tracks.Where(t => { try { return Repair(t); } catch (IOException) { return false; } }).ToList();
        if (tracks.Count == 0) return false;
        try { Mix(tracks, mixed); }
        catch (InvalidDataException) { File.Delete(mixed); return false; }
        foreach (var t in tracks) { try { File.Delete(t); } catch (IOException) { } }
        return true;
    }

    /// <summary>Loudness of 16-bit PCM samples, 0 (silence) to 1 (full scale).</summary>
    public static double Rms(ReadOnlySpan<byte> pcm16)
    {
        var count = pcm16.Length / 2;
        if (count == 0) return 0;
        double sum = 0;
        for (var i = 0; i < count; i++)
        {
            var v = BinaryPrimitives.ReadInt16LittleEndian(pcm16[(i * 2)..]) / 32768.0;
            sum += v * v;
        }
        return Math.Sqrt(sum / count);
    }

    private static bool Tag(byte[] b, int at, string tag) =>
        b[at] == tag[0] && b[at + 1] == tag[1] && b[at + 2] == tag[2] && b[at + 3] == tag[3];
}
