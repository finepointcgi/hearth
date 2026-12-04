using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Hearth.Core.Models;

namespace Hearth.Core.Services.Obsidian;

/// <summary>Which vault a bot works in, and whether a folder can be one.</summary>
public static class ObsidianVaults
{
    /// <summary>
    /// The vault <paramref name="bot"/> works in: its own when it has the Obsidian ability and a vault of its own, else the
    /// team vault when it has the ability or the team vault is shared with every bot. Plain chats (no bot) get the team
    /// vault only when it's shared with everyone. Null = no vault.
    /// </summary>
    public static string? For(Bot? bot, AppSettings s)
    {
        var team = Clean(s.Obsidian.VaultPath);
        if (bot is null) return s.Obsidian.EveryBot ? team : null;
        if (bot.Abilities.Obsidian && Clean(bot.Abilities.ObsidianVault) is { } own) return own;
        return bot.Abilities.Obsidian || s.Obsidian.EveryBot ? team : null;
    }

    /// <summary>Whether <paramref name="bot"/> may use the Obsidian tools (it has a vault to use them on).</summary>
    public static bool Allows(Bot? bot, AppSettings s) => For(bot, s) is not null;

    public static bool IsObsidianTool(string toolName) => toolName.StartsWith("obsidian_", StringComparison.Ordinal);

    /// <summary>Null when <paramref name="path"/> can be used as a vault; otherwise why not, for the person reading.</summary>
    public static string? Problem(string? path, IAppPaths? paths = null)
    {
        var p = Clean(path);
        if (p is null) return "Enter the vault's folder.";
        if (!Path.IsPathRooted(p)) return "Enter the full path to the vault's folder.";
        if (!Directory.Exists(p)) return $"Can't find the folder {p} (or Hearth isn't allowed to open it).";
        var full = Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (full == Path.GetPathRoot(full)?.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            || full.Equals(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            return "Pick the vault's own folder, not a whole drive or your home folder.";
        if (paths is not null && (full + Path.DirectorySeparatorChar).StartsWith(Path.GetFullPath(paths.DataDirectory) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return "That's inside Hearth's own data folder.";
        return null;
    }

    /// <summary>A one-line description of a vault folder that exists: an Obsidian vault, or a plain folder.</summary>
    public static string Describe(string path) =>
        Directory.Exists(Path.Combine(path, ".obsidian"))
            ? $"Obsidian vault \"{Path.GetFileName(path.TrimEnd('/', '\\'))}\""
            : "A folder Obsidian hasn't opened yet (open it in Obsidian with \"Open folder as vault\" to use it there)";

    public static string? Clean(string? path) => string.IsNullOrWhiteSpace(path) ? null : path.Trim().Trim('"');
}

/// <summary>A note found by a search, with the lines that matched.</summary>
public sealed record NoteMatch(string Path, string Title, string Snippet, int Score);

/// <summary>
/// An Obsidian vault on disk: a folder of Markdown notes. Notes are named like Obsidian names them (a path relative to the
/// vault, with or without ".md", or just a note's name as in a [[wikilink]]). Nothing is ever written outside the vault,
/// into a hidden folder (".obsidian" holds settings and plugins) or to anything but a Markdown note.
/// </summary>
public sealed partial class ObsidianVault(string root)
{
    public const int MaxNotes = 20_000;
    public const long MaxNoteBytes = 2_000_000;

    public string Root { get; } = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public string Name => Path.GetFileName(Root);

    /// <summary>The vault-relative path of a file, with forward slashes (how Obsidian shows it).</summary>
    public string Relative(string full) => Path.GetRelativePath(Root, full).Replace('\\', '/');

    /// <summary>A link that opens the note in Obsidian.</summary>
    public static string OpenUri(string fullPath) => "obsidian://open?path=" + Uri.EscapeDataString(fullPath.Replace('\\', '/'));

    /// <summary>"[[Project X|alias]]", "Project X#Heading", "Folder/Project X.md" → "Folder/Project X" style name.</summary>
    public static string CleanName(string name)
    {
        var n = name.Trim();
        if (n.StartsWith("[[") && n.EndsWith("]]")) n = n[2..^2];
        var cut = n.IndexOfAny(['|', '#', '^']);
        if (cut >= 0) n = n[..cut];
        n = n.Replace('\\', '/').Trim().TrimStart('/');
        return n.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? n[..^3] : n;
    }

    /// <summary>
    /// The full path for a note at <paramref name="relative"/> (".md" added when it has no extension). Throws when it would
    /// land outside the vault or in a hidden folder.
    /// </summary>
    public string PathFor(string relative)
    {
        var rel = CleanName(relative);
        if (rel.Length == 0) throw new ArgumentException("Give the note a name.");
        var segments = rel.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => s.StartsWith('.') || s.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new UnauthorizedAccessException("Note names can't start with a dot or contain characters like : * ? \" < > |.");
        var full = Path.GetFullPath(Path.Combine(Root, Path.Combine(segments) + ".md"));
        if (!full.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException("Notes must stay inside the vault.");
        return full;
    }

    /// <summary>A folder inside the vault (vault root for null/empty). Throws when it's outside or hidden.</summary>
    public string FolderFor(string? relative)
    {
        var rel = (relative ?? "").Replace('\\', '/').Trim().Trim('/');
        if (rel.Length == 0) return Root;
        if (rel.Split('/').Any(s => s.StartsWith('.'))) throw new UnauthorizedAccessException("Hidden folders are off limits.");
        var full = Path.GetFullPath(Path.Combine(Root, rel));
        if (!full.StartsWith(Root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) && full != Root)
            throw new UnauthorizedAccessException("Folders must stay inside the vault.");
        return full;
    }

    /// <summary>Every Markdown note in the vault (or a folder of it), skipping hidden folders like .obsidian and .trash.</summary>
    public IEnumerable<FileInfo> Notes(string? folder = null)
    {
        var start = FolderFor(folder);
        if (!Directory.Exists(start)) yield break;
        var pending = new Stack<string>([start]);
        var count = 0;
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            IEnumerable<string> files, dirs;
            try { files = Directory.EnumerateFiles(dir, "*.md"); dirs = Directory.EnumerateDirectories(dir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            foreach (var f in files)
            {
                if (++count > MaxNotes) yield break;
                yield return new FileInfo(f);
            }
            foreach (var d in dirs)
                if (!Path.GetFileName(d).StartsWith('.')) pending.Push(d);
        }
    }

    /// <summary>
    /// The note a name points at, as Obsidian resolves a [[link]]: the exact path first, then any note with that file name
    /// (the one with the shortest path when several share it). Null when there's none.
    /// </summary>
    public string? Find(string name)
    {
        var clean = CleanName(name);
        if (clean.Length == 0) return null;
        try
        {
            var exact = PathFor(clean);
            if (File.Exists(exact)) return exact;
        }
        catch (Exception ex) when (ex is ArgumentException or UnauthorizedAccessException) { return null; }
        var file = clean.Split('/')[^1];
        var folder = clean.Contains('/') ? clean[..clean.LastIndexOf('/')] : null;
        return Notes()
            .Where(f => Path.GetFileNameWithoutExtension(f.Name).Equals(file, StringComparison.OrdinalIgnoreCase)
                && (folder is null || Relative(f.DirectoryName!).EndsWith(folder, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(f => f.FullName.Length).Select(f => f.FullName).FirstOrDefault();
    }

    /// <summary>
    /// Notes matching every word of <paramref name="query"/> (in the name, tags or text), best first. "#tag" words must be
    /// tags of the note.
    /// </summary>
    public List<NoteMatch> Search(string query, string? folder = null, int limit = 15)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(w => w.Trim('"')).Where(w => w.Length > 0).ToList();
        var tags = words.Where(w => w.StartsWith('#') && w.Length > 1).Select(w => w[1..]).ToList();
        var terms = words.Where(w => !w.StartsWith('#')).ToList();
        if (words.Count == 0) return [];
        var found = new List<NoteMatch>();
        foreach (var f in Notes(folder))
        {
            if (f.Length > MaxNoteBytes) continue;
            string text;
            try { text = File.ReadAllText(f.FullName); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }
            var title = Path.GetFileNameWithoutExtension(f.Name);
            if (tags.Count > 0)
            {
                var noteTags = Tags(text);
                if (!tags.All(t => noteTags.Contains(t))) continue;
            }
            var score = 0;
            var ok = true;
            foreach (var t in terms)
            {
                var inTitle = title.Contains(t, StringComparison.OrdinalIgnoreCase);
                var inText = Count(text, t);
                if (!inTitle && inText == 0) { ok = false; break; }
                score += (inTitle ? 10 : 0) + Math.Min(inText, 10);
            }
            if (!ok) continue;
            found.Add(new NoteMatch(Relative(f.FullName), title, Snippet(text, terms), score + (tags.Count > 0 ? 5 : 0)));
        }
        return found.OrderByDescending(m => m.Score).ThenBy(m => m.Path, StringComparer.OrdinalIgnoreCase).Take(Math.Clamp(limit, 1, 50)).ToList();
    }

    /// <summary>Notes that link to the note at <paramref name="fullPath"/> ([[Name]], [[Folder/Name]] or a Markdown link).</summary>
    public List<string> Backlinks(string fullPath, int limit = 20)
    {
        var name = Path.GetFileNameWithoutExtension(fullPath);
        var rel = Relative(fullPath)[..^3];
        var link = new Regex(@"\[\[(" + Regex.Escape(name) + "|" + Regex.Escape(rel) + @")(\.md)?([|#^][^\]]*)?\]\]|\]\((?:[^)]*/)?" +
            Regex.Escape(Uri.EscapeDataString(name)).Replace("%20", "(?:%20| )") + @"\.md\)", RegexOptions.IgnoreCase);
        var from = new List<string>();
        foreach (var f in Notes())
        {
            if (f.FullName.Equals(fullPath, StringComparison.OrdinalIgnoreCase) || f.Length > MaxNoteBytes) continue;
            try { if (link.IsMatch(File.ReadAllText(f.FullName))) from.Add(Relative(f.FullName)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            if (from.Count >= limit) break;
        }
        return from;
    }

    /// <summary>The note's tags: "tags:" in its front matter and #tags in its text (without the #).</summary>
    public static HashSet<string> Tags(string text)
    {
        var tags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var (front, body) = SplitFrontMatter(text);
        if (front is not null)
        {
            var lines = front.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
            var at = lines.FindIndex(l => l.StartsWith("tags:", StringComparison.OrdinalIgnoreCase));
            if (at >= 0)
            {
                var value = lines[at][5..].Trim();
                if (value.Length > 0) foreach (var t in value.Trim('[', ']').Split(',')) Add(t);
                else
                    for (var i = at + 1; i < lines.Count && ListItem().Match(lines[i]) is { Success: true } item; i++)
                        Add(item.Groups[1].Value);
            }
        }
        foreach (Match m in InlineTag().Matches(body)) Add(m.Groups[1].Value);
        return tags;

        void Add(string t) { t = t.Trim().Trim('"', '\'').TrimStart('#'); if (t.Length > 0) tags.Add(t); }
    }

    /// <summary>The YAML front matter (between the leading "---" lines, without them) and the rest.</summary>
    public static (string? front, string body) SplitFrontMatter(string text)
    {
        if (!text.StartsWith("---")) return (null, text);
        var end = text.IndexOf("\n---", 3, StringComparison.Ordinal);
        if (end < 0) return (null, text);
        var after = text.IndexOf('\n', end + 4);
        return (text[3..end].Trim('\r', '\n'), after < 0 ? "" : text[(after + 1)..]);
    }

    public enum WriteMode { Create, Append, Prepend, Replace }

    /// <summary>The result of a write: where it went and what was there before (for undo; null = it's a new note).</summary>
    public sealed record WriteResult(string FullPath, string RelativePath, bool Created, string? Previous);

    /// <summary>
    /// Writes a note. Create fails if it exists; Append/Prepend add to it (creating it when missing; Prepend goes after the
    /// front matter); Replace overwrites it.
    /// </summary>
    public WriteResult Write(string name, string content, WriteMode mode)
    {
        var full = PathFor(name);
        var exists = File.Exists(full);
        if (exists && new FileInfo(full).Length > MaxNoteBytes) throw new InvalidOperationException("That note is too large to change here.");
        var previous = exists ? File.ReadAllText(full) : null;
        if (mode == WriteMode.Create && exists)
            throw new InvalidOperationException($"{Relative(full)} already exists. Append to it, or pick another name.");
        var text = (mode, previous) switch
        {
            (WriteMode.Append, { Length: > 0 } p) => p.TrimEnd('\r', '\n') + "\n\n" + content.Trim('\r', '\n') + "\n",
            (WriteMode.Prepend, { Length: > 0 } p) => PrependAfterFrontMatter(p, content),
            _ => content.TrimEnd('\r', '\n') + "\n",
        };
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text, new UTF8Encoding(false));
        return new WriteResult(full, Relative(full), !exists, previous);
    }

    private static string PrependAfterFrontMatter(string existing, string content)
    {
        var (front, body) = SplitFrontMatter(existing);
        var top = content.Trim('\r', '\n') + "\n\n" + body.TrimStart('\r', '\n');
        return front is null ? top : $"---\n{front}\n---\n{top}";
    }

    // ------------------------------------------------------------------ daily notes

    /// <summary>The Daily notes settings Obsidian keeps for this vault (folder, date format, template), or the defaults.</summary>
    public (string folder, string format, string? template) DailyNoteSettings()
    {
        var file = Path.Combine(Root, ".obsidian", "daily-notes.json");
        try
        {
            if (File.Exists(file) && JsonNode.Parse(File.ReadAllText(file)) is JsonObject o)
                return ((o["folder"]?.ToString() ?? "").Trim().Trim('/'),
                    o["format"]?.ToString() is { Length: > 0 } f ? f : "YYYY-MM-DD",
                    o["template"]?.ToString() is { Length: > 0 } t ? t : null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException) { }
        return ("", "YYYY-MM-DD", null);
    }

    /// <summary>The vault-relative name of the daily note for <paramref name="date"/>, as Obsidian would name it.</summary>
    public string DailyNoteName(DateTime date)
    {
        var (folder, format, _) = DailyNoteSettings();
        var name = MomentFormat.Format(date, format);
        return folder.Length == 0 ? name : $"{folder}/{name}";
    }

    /// <summary>The text a new daily note starts with: its template (with {{date}}, {{time}} and {{title}} filled in), or nothing.</summary>
    public string DailyNoteTemplate(DateTime date)
    {
        var (_, format, template) = DailyNoteSettings();
        if (template is null || Find(template) is not { } path) return "";
        try
        {
            var text = File.ReadAllText(path);
            var title = MomentFormat.Format(date, format).Split('/')[^1];
            return TemplateVar().Replace(text, m => m.Groups[1].Value.ToLowerInvariant() switch
            {
                "title" => title,
                "date" => MomentFormat.Format(date, m.Groups[2].Success ? m.Groups[2].Value : "YYYY-MM-DD"),
                "time" => MomentFormat.Format(date, m.Groups[2].Success ? m.Groups[2].Value : "HH:mm"),
                _ => m.Value,
            });
        }
        catch (IOException) { return ""; }
    }

    // ------------------------------------------------------------------ helpers

    private static int Count(string text, string term)
    {
        var n = 0;
        for (var i = text.IndexOf(term, StringComparison.OrdinalIgnoreCase); i >= 0 && n < 50; i = text.IndexOf(term, i + term.Length, StringComparison.OrdinalIgnoreCase)) n++;
        return n;
    }

    private static string Snippet(string text, IReadOnlyList<string> terms)
    {
        var (_, body) = SplitFrontMatter(text);
        var lines = body.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var hits = terms.Count == 0 ? lines.Take(1)
            : lines.Where(l => terms.Any(t => l.Contains(t, StringComparison.OrdinalIgnoreCase))).Take(2);
        var s = string.Join(" … ", hits.Select(l => l.Length > 160 ? l[..160] + "…" : l));
        return s.Length > 0 ? s : lines.FirstOrDefault() is { } first ? (first.Length > 160 ? first[..160] + "…" : first) : "";
    }

    [GeneratedRegex(@"^\s*-\s*(.+)$")] private static partial Regex ListItem();
    [GeneratedRegex(@"(?<![\w/&#])#([\p{L}\p{N}_/-]*[\p{L}_/-][\p{L}\p{N}_/-]*)")] private static partial Regex InlineTag();
    [GeneratedRegex(@"\{\{\s*(date|time|title)\s*(?::\s*([^}]+?))?\s*\}\}", RegexOptions.IgnoreCase)] private static partial Regex TemplateVar();
}

/// <summary>
/// Formats a date with a moment.js pattern ("YYYY-MM-DD", "dddd, MMMM Do YYYY", "[Week] WW"), which is how Obsidian
/// names daily notes.
/// </summary>
public static class MomentFormat
{
    private static readonly string[] Tokens =
        ["YYYY", "GGGG", "gggg", "MMMM", "dddd", "MMM", "ddd", "YY", "MM", "DD", "Do", "dd", "WW", "ww", "HH", "hh", "mm", "ss",
         "M", "D", "d", "W", "w", "H", "h", "m", "s", "A", "a"];

    public static string Format(DateTime d, string pattern)
    {
        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        for (var i = 0; i < pattern.Length;)
        {
            if (pattern[i] == '[')
            {
                var end = pattern.IndexOf(']', i + 1);
                if (end < 0) { sb.Append(pattern[(i + 1)..]); break; }
                sb.Append(pattern, i + 1, end - i - 1);
                i = end + 1;
                continue;
            }
            var token = Tokens.FirstOrDefault(t => string.CompareOrdinal(pattern, i, t, 0, t.Length) == 0);
            if (token is null) { sb.Append(pattern[i++]); continue; }
            var week = ISOWeek.GetWeekOfYear(d);
            sb.Append(token switch
            {
                "YYYY" => d.Year.ToString("0000", inv),
                "GGGG" or "gggg" => ISOWeek.GetYear(d).ToString("0000", inv),
                "YY" => (d.Year % 100).ToString("00", inv),
                "MMMM" => d.ToString("MMMM", inv),
                "MMM" => d.ToString("MMM", inv),
                "MM" => d.Month.ToString("00", inv),
                "M" => d.Month.ToString(inv),
                "DD" => d.Day.ToString("00", inv),
                "D" => d.Day.ToString(inv),
                "Do" => d.Day + Ordinal(d.Day),
                "dddd" => d.ToString("dddd", inv),
                "ddd" => d.ToString("ddd", inv),
                "dd" => d.ToString("ddd", inv)[..2],
                "d" => ((int)d.DayOfWeek).ToString(inv),
                "WW" or "ww" => week.ToString("00", inv),
                "W" or "w" => week.ToString(inv),
                "HH" => d.Hour.ToString("00", inv),
                "H" => d.Hour.ToString(inv),
                "hh" => (d.Hour % 12 == 0 ? 12 : d.Hour % 12).ToString("00", inv),
                "h" => (d.Hour % 12 == 0 ? 12 : d.Hour % 12).ToString(inv),
                "mm" => d.Minute.ToString("00", inv),
                "m" => d.Minute.ToString(inv),
                "ss" => d.Second.ToString("00", inv),
                "s" => d.Second.ToString(inv),
                "A" => d.Hour < 12 ? "AM" : "PM",
                "a" => d.Hour < 12 ? "am" : "pm",
                _ => token,
            });
            i += token.Length;
        }
        return sb.ToString();
    }

    private static string Ordinal(int day) => (day % 100) is 11 or 12 or 13 ? "th" : (day % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" };
}
