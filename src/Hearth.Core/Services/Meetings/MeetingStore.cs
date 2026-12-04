using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Hearth.Core.Services.Meetings;

/// <summary>A meeting whose notes were written: what was said and decided, and where its files were saved.</summary>
public sealed class SavedMeeting
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>Its title and invitees came from an Outlook event on this PC, so it's kept to local models.</summary>
    public bool FromOutlook { get; set; }
    public DateTimeOffset StartedAt { get; set; }
    public double Seconds { get; set; }
    [JsonIgnore] public TimeSpan Length => TimeSpan.FromSeconds(Seconds);
    /// <summary>The bot that wrote the notes (null = none).</summary>
    public string? BotId { get; set; }
    public string? BotName { get; set; }
    /// <summary>What was recorded, e.g. "Speakers (Realtek) and Microphone (USB headset)".</summary>
    public string Sources { get; set; } = "";
    /// <summary>The notes (Markdown: summary, decisions, action items, open questions, discussion).</summary>
    public string Notes { get; set; } = "";
    /// <summary>The transcript: paragraphs starting with a **[mm:ss]** time.</summary>
    public string Transcript { get; set; } = "";
    /// <summary>Where the notes were saved, in words ("the Obsidian vault \"Work\" (Meetings)").</summary>
    public string Where { get; set; } = "";
    public string? NotePath { get; set; }
    public string? TranscriptPath { get; set; }
    public string? AudioPath { get; set; }
    /// <summary>Opens the notes in Obsidian, when they're in a vault.</summary>
    public string? OpenUri { get; set; }

    /// <summary>The first line of the summary, for lists.</summary>
    [JsonIgnore]
    public string Gist => Notes.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("- ") && !l.StartsWith("- ["))?[2..] ?? "";
}

/// <summary>A piece of a transcript: when it was said and the words.</summary>
public sealed record TranscriptPart(string Stamp, string Text);

/// <summary>
/// The meetings Hearth wrote notes for, one JSON file each in its data folder (backed up with everything else). The notes
/// and transcript are kept here as well as in the vault or folder they were saved to, so the Meetings page and the bots
/// still have them if those files are moved.
/// </summary>
public sealed partial class MeetingStore(IAppPaths paths)
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private List<SavedMeeting>? _cache;

    public event Action? Changed;

    private string Folder => Path.Combine(paths.DataDirectory, "meetings", "saved");

    private string FileFor(string id) =>
        IdPattern().IsMatch(id) ? Path.Combine(Folder, id + ".json") : throw new ArgumentException("Not a meeting.");

    /// <summary>Every saved meeting, newest first.</summary>
    public async Task<List<SavedMeeting>> ListAsync()
    {
        await _lock.WaitAsync();
        try
        {
            if (_cache is null)
            {
                var list = new List<SavedMeeting>();
                if (Directory.Exists(Folder))
                    foreach (var f in Directory.EnumerateFiles(Folder, "*.json"))
                        if (await Json.ReadAsync<SavedMeeting>(f) is { Id.Length: > 0 } m) list.Add(m);
                _cache = list;
            }
            return _cache.OrderByDescending(m => m.StartedAt).ToList();
        }
        finally { _lock.Release(); }
    }

    public async Task<SavedMeeting?> GetAsync(string id) =>
        IdPattern().IsMatch(id) ? (await ListAsync()).FirstOrDefault(m => m.Id == id) : null;

    public async Task SaveAsync(SavedMeeting meeting)
    {
        var path = FileFor(meeting.Id);
        await _lock.WaitAsync();
        try
        {
            await Json.WriteAtomicAsync(path, meeting);
            _cache?.RemoveAll(m => m.Id == meeting.Id);
            _cache?.Add(meeting);
        }
        finally { _lock.Release(); }
        Changed?.Invoke();
    }

    /// <summary>
    /// Removes a meeting from Hearth. With <paramref name="files"/>, also deletes the note, transcript and audio it saved
    /// (only those files). Returns the files that couldn't be deleted.
    /// </summary>
    public async Task<List<string>> DeleteAsync(string id, bool files = false)
    {
        var path = FileFor(id);
        var left = new List<string>();
        await _lock.WaitAsync();
        try
        {
            var m = _cache?.FirstOrDefault(x => x.Id == id) ?? await Json.ReadAsync<SavedMeeting>(path);
            if (files && m is not null)
                foreach (var f in new[] { m.NotePath, m.TranscriptPath, m.AudioPath }.OfType<string>())
                {
                    try { if (File.Exists(f)) File.Delete(f); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { left.Add(f); }
                }
            if (File.Exists(path)) File.Delete(path);
            _cache?.RemoveAll(x => x.Id == id);
        }
        finally { _lock.Release(); }
        Changed?.Invoke();
        return left;
    }

    /// <summary>Meetings whose title, notes or transcript contain every word of <paramref name="query"/>, best first, with a snippet.</summary>
    public static List<(SavedMeeting meeting, string snippet)> Search(IEnumerable<SavedMeeting> meetings, string query)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0) return meetings.Select(m => (m, m.Gist)).ToList();
        var found = new List<(SavedMeeting m, string snippet, int score)>();
        foreach (var m in meetings)
        {
            var all = $"{m.Title}\n{m.Notes}\n{m.Transcript}";
            if (!words.All(w => all.Contains(w, StringComparison.OrdinalIgnoreCase))) continue;
            var score = words.Sum(w => (m.Title.Contains(w, StringComparison.OrdinalIgnoreCase) ? 10 : 0) + (m.Notes.Contains(w, StringComparison.OrdinalIgnoreCase) ? 3 : 0));
            found.Add((m, Snippet(m, words), score));
        }
        return found.OrderByDescending(f => f.score).ThenByDescending(f => f.m.StartedAt).Select(f => (f.m, f.snippet)).ToList();
    }

    private static string Snippet(SavedMeeting m, string[] words)
    {
        foreach (var source in new[] { m.Notes, m.Transcript })
            foreach (var line in source.Split('\n'))
                if (words.Any(w => line.Contains(w, StringComparison.OrdinalIgnoreCase)))
                {
                    var text = Strip().Replace(line, "").Trim().TrimStart('-', ' ');
                    var at = Math.Max(0, words.Select(w => text.IndexOf(w, StringComparison.OrdinalIgnoreCase)).Where(i => i >= 0).DefaultIfEmpty(0).Min() - 60);
                    var cut = text[at..];
                    return (at > 0 ? "…" : "") + (cut.Length > 180 ? cut[..180] + "…" : cut);
                }
        return m.Gist;
    }

    /// <summary>The transcript as timed pieces ("**[05:00]** words" paragraphs).</summary>
    public static List<TranscriptPart> Parts(string transcript)
    {
        var parts = new List<TranscriptPart>();
        foreach (var para in transcript.Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var m = Timed().Match(para);
            parts.Add(m.Success ? new TranscriptPart(m.Groups[1].Value, m.Groups[2].Value.Trim()) : new TranscriptPart("", para));
        }
        return parts;
    }

    [GeneratedRegex(@"^[0-9]{8}-[0-9]{6}-[0-9a-f]{4}$")] private static partial Regex IdPattern();
    [GeneratedRegex(@"^\*\*\[([0-9:]+)\]\*\*\s*([\s\S]*)$")] private static partial Regex Timed();
    [GeneratedRegex(@"\*\*\[[0-9:]+\]\*\*")] private static partial Regex Strip();
}
