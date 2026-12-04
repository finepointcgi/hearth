using System.Text.RegularExpressions;

namespace Hearth.Core.Services.Mail;

/// <summary>Turns Outlook's plain-text bodies into something worth indexing and reading.</summary>
public static partial class MailText
{
    /// <summary>Longest body kept per message (characters).</summary>
    public const int MaxBody = 30_000;

    /// <summary>
    /// Tidies a body: link targets Outlook adds after link text (Safe Links can be 500+ characters), runs of blank
    /// lines, non-breaking spaces. Capped at <see cref="MaxBody"/>.
    /// </summary>
    public static string Clean(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        var s = body.Replace("\r\n", "\n").Replace('\r', '\n').Replace(' ', ' ').Replace("​", "");
        s = LinkTarget().Replace(s, "");          // "Click here<https://nam12.safelinks…>" → "Click here"
        s = MailtoTarget().Replace(s, "");        // "anna@acme.com<mailto:anna@acme.com>" → "anna@acme.com"
        s = LongUrl().Replace(s, "[link]");
        s = TrailingSpace().Replace(s, "\n");
        s = BlankLines().Replace(s, "\n\n").Trim();
        return s.Length <= MaxBody ? s : s[..MaxBody] + "\n[…]";
    }

    /// <summary>
    /// What this message itself says: the text before the quoted earlier messages of a reply or forward. Returns the
    /// whole body when nothing precedes the quote (a forward with no note).
    /// </summary>
    public static (string own, string quoted) Split(string body)
    {
        if (body.Length == 0) return ("", "");
        var lines = body.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            var cut = OriginalMessage().IsMatch(line) || Underscores().IsMatch(line)
                || line.StartsWith('>')
                || OnWrote().IsMatch(line) || (i + 1 < lines.Length && OnWrote().IsMatch(line + " " + lines[i + 1].Trim()) && line.StartsWith("On "))
                || (HeaderFrom().IsMatch(line) && lines.Skip(i + 1).Take(4).Any(l => HeaderSent().IsMatch(l.Trim())));
            if (!cut) continue;
            var own = string.Join('\n', lines[..i]).Trim();
            var quoted = string.Join('\n', lines[i..]).Trim();
            return own.Length == 0 ? (body, "") : (own, quoted);
        }
        return (body, "");
    }

    /// <summary>The first of <paramref name="markings"/> found as a whole word in the subject, body or labels; null when none.</summary>
    public static string? Marking(IReadOnlyList<string> markings, params string?[] texts)
    {
        foreach (var raw in markings)
        {
            var m = raw.Trim();
            if (m.Length == 0) continue;
            var re = new Regex($@"(?<![\p{{L}}\p{{N}}]){Regex.Escape(m).Replace(@"\ ", @"\s+")}(?![\p{{L}}\p{{N}}])",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));
            if (texts.Any(t => !string.IsNullOrEmpty(t) && re.IsMatch(t))) return m;
        }
        return null;
    }

    /// <summary>The markings list in a stable form, to notice when it changes.</summary>
    public static string MarkingsKey(IEnumerable<string> markings) =>
        string.Join("\n", markings.Select(m => m.Trim().ToLowerInvariant()).Where(m => m.Length > 0).Distinct().Order(StringComparer.Ordinal));

    /// <summary>
    /// A meeting's notes without the join details Teams, Zoom and Webex add: Teams' block between underscore lines,
    /// join links, one-tap dial strings, and passcode, PIN and password lines. Whether it's online is kept separately.
    /// </summary>
    public static string Agenda(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return "";
        var lines = body.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var kept = new List<string>(lines.Length);
        var inJoinBlock = false;
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].Trim();
            if (Underscores().IsMatch(line))
            {
                if (inJoinBlock) { inJoinBlock = false; continue; }
                if (lines.Skip(i + 1).Take(4).Any(l => JoinHeading().IsMatch(l))) { inJoinBlock = true; continue; }
            }
            if (!inJoinBlock && !Secret().IsMatch(line)) kept.Add(lines[i]);
        }
        return JoinLink().Replace(Clean(string.Join('\n', kept)), "[join link]");
    }

    /// <summary>The meeting is held online (Teams, Zoom, Webex, Google Meet…), going by its location and notes.</summary>
    public static bool IsOnline(params string?[] texts) =>
        texts.Any(t => !string.IsNullOrEmpty(t) && (JoinLink().IsMatch(t) || OnlineName().IsMatch(t)));

    /// <summary>"RE: FW: Budget" → "budget", for grouping a thread when Outlook gives no conversation id.</summary>
    public static string Topic(string subject) => Prefix().Replace(subject.Trim(), "").Trim().ToLowerInvariant();

    [GeneratedRegex(@"<(?:https?://|www\.)[^<>\s]*>", RegexOptions.IgnoreCase)] private static partial Regex LinkTarget();
    [GeneratedRegex(@"<mailto:[^<>\s]*>", RegexOptions.IgnoreCase)] private static partial Regex MailtoTarget();
    [GeneratedRegex(@"https?://\S{150,}", RegexOptions.IgnoreCase)] private static partial Regex LongUrl();
    [GeneratedRegex(@"[ \t]+\n")] private static partial Regex TrailingSpace();
    [GeneratedRegex(@"\n[ \t]*(\n[ \t]*){2,}")] private static partial Regex BlankLines();
    [GeneratedRegex(@"^-{2,}\s*(Original Message|Forwarded message)\s*-{2,}", RegexOptions.IgnoreCase)] private static partial Regex OriginalMessage();
    [GeneratedRegex(@"^_{10,}$")] private static partial Regex Underscores();
    [GeneratedRegex(@"^On .{4,200} wrote:$")] private static partial Regex OnWrote();
    [GeneratedRegex(@"^\*?From:\*?\s+\S")] private static partial Regex HeaderFrom();
    [GeneratedRegex(@"^\*?(Sent|Date):\*?\s+\S")] private static partial Regex HeaderSent();
    [GeneratedRegex(@"^((re|fw|fwd|aw|wg|sv|vs|tr|rv)\s*(\[\d+\])?\s*:\s*)+", RegexOptions.IgnoreCase)] private static partial Regex Prefix();
    [GeneratedRegex(@"^\s*(Microsoft Teams|Join (on your computer|the meeting|Zoom|with|by phone)|Click here to join)", RegexOptions.IgnoreCase)] private static partial Regex JoinHeading();
    [GeneratedRegex(@"^((meeting\s+)?(passcode|password|pin|access code|host key)\s*[:#]|\+?\d[\d\s().-]{6,},,)", RegexOptions.IgnoreCase)] private static partial Regex Secret();
    [GeneratedRegex(@"https?://[^\s<>""]*(zoom\.us|zoomgov\.com|teams\.microsoft\.com|teams\.live\.com|webex\.com|meet\.google\.com|gotomeet\w*\.com|bluejeans\.com|chime\.aws)[^\s<>""]*", RegexOptions.IgnoreCase)] private static partial Regex JoinLink();
    [GeneratedRegex(@"\b(Microsoft Teams Meeting|Zoom Meeting|Webex Meeting|Google Meet)\b", RegexOptions.IgnoreCase)] private static partial Regex OnlineName();
}
