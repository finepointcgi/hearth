using System.Globalization;
using System.Text.RegularExpressions;
using Hearth.Core.Models;
using Microsoft.Data.Sqlite;

namespace Hearth.Core.Services.Mail;

/// <summary>One indexed email.</summary>
public sealed record MailRecord(long Id, string Folder, bool Sent, DateTimeOffset When, string FromName, string FromAddress,
    string To, string Cc, string Subject, string Body, bool Protected, IReadOnlyList<string> Attachments, string ConversationId,
    bool Unread, int Importance, string Categories, string Labels)
{
    public string From => FromAddress.Length == 0 ? FromName
        : FromName.Length == 0 || FromName.Equals(FromAddress, StringComparison.OrdinalIgnoreCase) ? FromAddress : $"{FromName} <{FromAddress}>";
}

public sealed record MailHit(MailRecord Mail, string Snippet);

/// <summary>Where the index stands, for the settings card.</summary>
public sealed record MailIndexStatus(int Messages, int LeftOut, DateTimeOffset? Oldest, DateTimeOffset? LastSync, string? Error,
    int Events = 0, DateTimeOffset? CalendarSync = null, string? CalendarError = null);

/// <summary>One indexed calendar event (one occurrence, for a recurring meeting).</summary>
public sealed record EventRecord(long Id, DateTimeOffset Start, DateTimeOffset End, bool AllDay, string Subject, string Location,
    string Organizer, string Required, string Optional, string Body, string Categories, int Busy, int Response, bool Recurring,
    bool Meeting, bool Cancelled, bool Private, bool Online, string Addresses = "");

/// <summary>A search of the index. Words match the subject, people, body and attachment names.</summary>
public sealed partial class MailQuery
{
    public string? Words { get; set; }
    public string? From { get; set; }
    /// <summary>Matches To, Cc and recipients' addresses.</summary>
    public string? To { get; set; }
    public string? Subject { get; set; }
    public string? Folder { get; set; }
    /// <summary>On or after (local midnight for a date).</summary>
    public DateTimeOffset? After { get; set; }
    /// <summary>Before (local midnight for a date).</summary>
    public DateTimeOffset? Before { get; set; }
    public bool UnreadOnly { get; set; }
    public bool WithAttachments { get; set; }
    /// <summary>true: only what the user sent; false: only what they received; null: both.</summary>
    public bool? Sent { get; set; }
    /// <summary>Newest first instead of best match first.</summary>
    public bool Newest { get; set; }
    /// <summary>Only messages with every word (a search otherwise falls back to any of them when none has all).</summary>
    public bool AllWords { get; set; }
    public int Max { get; set; } = 10;

    public bool IsEmpty => string.IsNullOrWhiteSpace(Words) && string.IsNullOrWhiteSpace(From) && string.IsNullOrWhiteSpace(To)
        && string.IsNullOrWhiteSpace(Subject) && string.IsNullOrWhiteSpace(Folder) && After is null && Before is null
        && !UnreadOnly && !WithAttachments && Sent is null;

    /// <summary>
    /// Reads search text with Gmail/Outlook-style filters: from:anna to:"Bob Lee" subject:budget folder:projects
    /// after:2026-01-01 before:2026-02-01 is:unread has:attachment in:sent. Everything else is words.
    /// </summary>
    public static MailQuery Parse(string? text)
    {
        var q = new MailQuery();
        if (string.IsNullOrWhiteSpace(text)) return q;
        var words = new List<string>();
        foreach (Match m in Token().Matches(text))
        {
            var key = m.Groups["key"].Value.ToLowerInvariant();
            var value = m.Groups["value"].Value.Trim('"');
            if (key.Length == 0 || value.Length == 0) { words.Add(m.Value); continue; }
            switch (key)
            {
                case "from": q.From = value; break;
                case "to" or "cc": q.To = value; break;
                case "subject": q.Subject = value; break;
                case "folder": q.Folder = value; break;
                case "in" when value.Equals("sent", StringComparison.OrdinalIgnoreCase): q.Sent = true; break;
                case "in" when value.Equals("inbox", StringComparison.OrdinalIgnoreCase): q.Sent = false; break;
                case "in": q.Folder = value; break;
                case "after" or "since" when Date(value) is { } a: q.After = a; break;
                case "before" or "until" when Date(value) is { } b: q.Before = b; break;
                case "is" when value.Equals("unread", StringComparison.OrdinalIgnoreCase): q.UnreadOnly = true; break;
                case "has" when value.StartsWith("attachment", StringComparison.OrdinalIgnoreCase): q.WithAttachments = true; break;
                default: words.Add(m.Value); break; // "re:budget", "10:30"…
            }
        }
        q.Words = string.Join(' ', words);
        return q;
    }

    /// <summary>A date or date and time, read as local time.</summary>
    public static DateTimeOffset? Date(string? s) =>
        DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var d) ? d
        : DateTimeOffset.TryParse(s, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out d) ? d : null;

    [GeneratedRegex(@"(?<key>[A-Za-z]+):(?<value>""[^""]*""|\S+)|""[^""]*""|\S+")] private static partial Regex Token();
}

/// <summary>
/// Email from Outlook (classic) on this computer, copied into a local full-text index (SQLite FTS5) so bots can search
/// it quickly, even while Outlook is closed. Hearth reads Outlook only while it's open: new mail is picked up every few
/// minutes, and messages deleted or moved out of the indexed folders drop out. Messages with a marking the user listed
/// (CUI, ITAR…) are never copied. The index stays in Hearth's data folder and isn't backed up.
/// </summary>
public sealed partial class OutlookMailIndex : IDisposable
{
    /// <summary>Most messages indexed (newest first) across all folders.</summary>
    public const int MaxMessages = 50_000;
    private const int Batch = 20;
    /// <summary>The calendar is kept from this many days back…</summary>
    public const int CalendarDaysBack = 30;
    /// <summary>…to this many days ahead.</summary>
    public const int CalendarDaysAhead = 90;
    /// <summary>Most events (occurrences) kept.</summary>
    public const int MaxEvents = 3_000;

    private readonly IAppPaths _paths;
    private readonly SettingsStore _settings;
    private readonly IOutlookClassic _outlook;
    private readonly PlatformInfo? _platform;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly SemaphoreSlim _initLock = new(1, 1);
    private bool _ready;
    private Timer? _timer;
    private DateTimeOffset _lastAttempt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastCalendar = DateTimeOffset.MinValue;
    /// <summary>Outlook refused access: background checks wait until the user tries again.</summary>
    private bool _paused;

    public OutlookMailIndex(IAppPaths paths, SettingsStore settings, IOutlookClassic outlook, PlatformInfo? platform = null)
    {
        _paths = paths;
        _settings = settings;
        _outlook = outlook;
        _platform = platform;
    }

    public string DatabasePath => Path.Combine(_paths.DataDirectory, "outlook", "mail.db");
    private string ConnectionString => new SqliteConnectionStringBuilder { DataSource = DatabasePath, Pooling = false }.ToString();

    /// <summary>The index changed, or a check started, moved on or finished.</summary>
    public event Action? Changed;
    /// <summary>What a check is doing right now ("Inbox: 40 of 900"); null when none is running.</summary>
    public string? Progress { get; private set; }
    public bool Syncing => Progress is not null;

    /// <summary>Why Outlook email can't be used here; null when it can.</summary>
    public string? Problem() =>
        _platform is { IsMobile: true } ? "Outlook (classic) email works in the Windows desktop app."
        : _platform is { AccountMayUseComputer: false } ? "This account isn't allowed to use this computer's Outlook (the owner can allow it in Settings → Accounts)."
        : _outlook.Problem();

    public bool OutlookOpen => _outlook.IsRunning;

    /// <summary>Checks for new mail on a timer while Outlook is open and indexing is on.</summary>
    public void EnsureStarted() => _timer ??= new Timer(_ => _ = TickAsync(), null, TimeSpan.FromSeconds(45), TimeSpan.FromMinutes(1));

    private async Task TickAsync()
    {
        try
        {
            var s = (await _settings.GetAsync()).OutlookMail;
            if (!s.Enabled || s.EveryMinutes <= 0 || _paused || Syncing || Problem() is not null || !_outlook.IsRunning) return;
            if (DateTimeOffset.Now - _lastAttempt < TimeSpan.FromMinutes(s.EveryMinutes)) return;
            await SyncAsync();
        }
        catch { /* shown on the card next time */ }
    }

    /// <summary>
    /// Before a search: picks up mail that arrived since the last check when that was a while ago, waiting at most
    /// <paramref name="wait"/> (a long first index carries on in the background).
    /// </summary>
    public async Task RefreshAsync(TimeSpan wait, CancellationToken ct)
    {
        var s = (await _settings.GetAsync()).OutlookMail;
        if (!s.Enabled || _paused || Syncing || Problem() is not null || !_outlook.IsRunning) return;
        if (DateTimeOffset.Now - _lastAttempt < TimeSpan.FromMinutes(2)) return;
        try { await SyncAsync().WaitAsync(wait, ct); }
        catch (TimeoutException) { }
    }

    /// <summary>
    /// Before a calendar answer: reads the calendar again (a few seconds) when that was over two minutes ago, waiting
    /// at most <paramref name="wait"/>. Skipped while a full check runs; it reads the calendar first.
    /// </summary>
    public async Task RefreshCalendarAsync(TimeSpan wait, CancellationToken ct)
    {
        var s = (await _settings.GetAsync()).OutlookMail;
        if (!s.Enabled || !s.Calendar || _paused || Syncing || Problem() is not null || !_outlook.IsRunning) return;
        if (DateTimeOffset.Now - _lastCalendar < TimeSpan.FromMinutes(2)) return;
        try { await CalendarOnlyAsync(s).WaitAsync(wait, ct); }
        catch (TimeoutException) { }
    }

    private async Task CalendarOnlyAsync(OutlookMailSettings s)
    {
        if (!await _syncLock.WaitAsync(0)) return;
        try
        {
            await using var c = await OpenAsync();
            await SyncCalendarAsync(c, s, CancellationToken.None);
        }
        catch (OutlookUnavailableException ex) { if (ex.Denied) _paused = true; }
        catch { /* shown on the card after the next full check */ }
        finally
        {
            Progress = null;
            _syncLock.Release();
            Changed?.Invoke();
        }
    }

    // ------------------------------------------------------------------ indexing

    /// <summary>
    /// Brings the index up to date with Outlook: new and changed messages are read, ones that are gone are removed.
    /// Returns a message for the person when it couldn't (null when it worked or a check was already running).
    /// </summary>
    /// <param name="manual">The person asked (clears a pause after Outlook refused access).</param>
    public async Task<string?> SyncAsync(bool manual = false, CancellationToken ct = default)
    {
        var s = (await _settings.GetAsync()).OutlookMail;
        if (!s.Enabled) return "Turn on Outlook email first.";
        if (Problem() is { } problem) return problem;
        if (!_outlook.IsRunning) return "Open Outlook (classic), then try again. Hearth reads your mail only while Outlook is open.";
        if (!await _syncLock.WaitAsync(0, ct)) return null;
        if (manual) _paused = false;
        _lastAttempt = DateTimeOffset.Now;
        string? error = null;
        try
        {
            Report("Finding your mail folders…");
            var since = DateTime.UtcNow.AddDays(-Math.Clamp(s.Days, 1, 3650));
            var folders = await _outlook.RunAsync(o => o.Folders(s.Folders), ct);
            if (folders.Count == 0) throw new OutlookUnavailableException("Outlook didn't list any mail folders.");
            await using var c = await OpenAsync();
            await PurgeAsync(c, since, folders, s.SkipMarkings);
            await SyncCalendarAsync(c, s, ct); // first: it's quick, and a first mail index can take minutes

            var budget = MaxMessages;
            foreach (var f in folders)
            {
                if (budget <= 0) break;
                ct.ThrowIfCancellationRequested();
                Report($"{f.Path}: looking for new mail…");
                var listing = await _outlook.RunAsync(o => o.List(f, since, budget), ct);
                budget -= listing.Count;
                await SyncFolderAsync(c, f, listing, s.SkipMarkings, ct);
            }
            await SetMetaAsync(c, "last_sync", DateTimeOffset.Now.ToString("O"));
            await SetMetaAsync(c, "error", null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { error = "Stopped."; }
        catch (Exception ex)
        {
            error = ex is OutlookUnavailableException ? ex.Message : $"Couldn't index your mail: {ex.Message}";
            if (ex is OutlookUnavailableException { Denied: true }) _paused = true;
            try { await using var c = await OpenAsync(); await SetMetaAsync(c, "error", error); } catch { /* best effort */ }
        }
        finally
        {
            Progress = null;
            _syncLock.Release();
            Changed?.Invoke();
        }
        return error;
    }

    private void Report(string progress)
    {
        Progress = progress;
        Changed?.Invoke();
    }

    private async Task SyncFolderAsync(SqliteConnection c, OutlookFolder f, IReadOnlyList<OutlookListing> listing, IReadOnlyList<string> markings,
        CancellationToken ct)
    {
        var known = new Dictionary<string, (long id, long modified, bool unread)>(StringComparer.Ordinal);
        await using (var cmd = Cmd(c, null, "SELECT entry_id, id, modified, unread FROM messages WHERE folder = $f", ("$f", f.Path)))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) known[r.GetString(0)] = (r.GetInt64(1), r.GetInt64(2), r.GetInt64(3) != 0);
        var skipped = new Dictionary<string, long>(StringComparer.Ordinal);
        await using (var cmd = Cmd(c, null, "SELECT entry_id, modified FROM skipped WHERE folder = $f", ("$f", f.Path)))
        await using (var r = await cmd.ExecuteReaderAsync(ct))
            while (await r.ReadAsync(ct)) skipped[r.GetString(0)] = r.GetInt64(1);

        var listed = listing.Select(l => l.EntryId).ToHashSet(StringComparer.Ordinal);
        var toRead = new List<OutlookListing>();
        await using (var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct))
        {
            // Gone from this folder (deleted, moved, or now older than the window).
            foreach (var (entry, k) in known.Where(k => !listed.Contains(k.Key))) await DeleteAsync(c, tx, k.id);
            foreach (var entry in skipped.Keys.Where(e => !listed.Contains(e)))
                await ExecAsync(c, tx, "DELETE FROM skipped WHERE entry_id = $e", ("$e", entry));
            foreach (var l in listing)
            {
                var modified = Unix(l.ModifiedUtc);
                if (known.TryGetValue(l.EntryId, out var k))
                {
                    if (Math.Abs(k.modified - modified) > 1) toRead.Add(l);
                    else if (l.Unread is { } unread && unread != k.unread)
                        await ExecAsync(c, tx, "UPDATE messages SET unread = $u WHERE id = $id", ("$u", unread ? 1 : 0), ("$id", k.id));
                }
                else if (!skipped.TryGetValue(l.EntryId, out var sm) || Math.Abs(sm - modified) > 1) toRead.Add(l);
            }
            await tx.CommitAsync(ct);
        }

        for (var i = 0; i < toRead.Count; i += Batch)
        {
            ct.ThrowIfCancellationRequested();
            Report(toRead.Count <= Batch ? $"{f.Path}: reading new mail…" : $"{f.Path}: {i:N0} of {toRead.Count:N0}");
            var batch = toRead.Skip(i).Take(Batch).ToList();
            var items = await _outlook.RunAsync(o => batch.Select(l => (l, m: ReadSafely(o, f, l.EntryId))).ToList(), ct);
            await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct);
            foreach (var (l, m) in items)
            {
                if (m is null) continue; // gone since the listing, or not an email: the next check sorts it out
                if (MailText.Marking(markings, m.Subject, m.Body, m.Labels, string.Join(' ', m.Attachments), m.Categories) is not null)
                {
                    if (await IdOfAsync(c, tx, l.EntryId) is { } old) await DeleteAsync(c, tx, old);
                    await ExecAsync(c, tx, "INSERT OR REPLACE INTO skipped(entry_id, folder, received, modified) VALUES ($e, $f, $r, $m)",
                        ("$e", l.EntryId), ("$f", f.Path), ("$r", Unix(m.ReceivedUtc)), ("$m", Unix(l.ModifiedUtc)));
                }
                else await UpsertAsync(c, tx, f, l, m);
            }
            await tx.CommitAsync(ct);
            Changed?.Invoke();
        }
    }

    /// <summary>One message that can't be read shouldn't stop the rest; Outlook refusing access or closing should.</summary>
    private static OutlookMessage? ReadSafely(IOutlookSession o, OutlookFolder f, string entryId)
    {
        try { return o.Read(f, entryId); }
        catch (OutlookUnavailableException) { throw; }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    /// <summary>
    /// Brings the calendar copy up to date, from <see cref="CalendarDaysBack"/> days ago to <see cref="CalendarDaysAhead"/>
    /// ahead: new and changed events are read, ones that are gone or moved out of the window are removed, and marked
    /// ones are left out. A calendar that can't be read doesn't stop the mail.
    /// </summary>
    private async Task SyncCalendarAsync(SqliteConnection c, OutlookMailSettings s, CancellationToken ct)
    {
        if (!s.Calendar)
        {
            await ExecAsync(c, null, "DELETE FROM events; DELETE FROM skipped_events;");
            await SetMetaAsync(c, "calendar_sync", null);
            await SetMetaAsync(c, "calendar_error", null);
            return;
        }
        _lastCalendar = DateTimeOffset.Now;
        Report("Reading your calendar…");
        try
        {
            var from = DateTime.Today.AddDays(-CalendarDaysBack).ToUniversalTime();
            var to = DateTime.Today.AddDays(CalendarDaysAhead + 1).ToUniversalTime();
            var known = new Dictionary<string, DateTime>(StringComparer.Ordinal);
            await using (var cmd = Cmd(c, null, "SELECT key, modified FROM events UNION ALL SELECT key, modified FROM skipped_events"))
            await using (var r = await cmd.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct)) known[r.GetString(0)] = DateTimeOffset.FromUnixTimeSeconds(r.GetInt64(1)).UtcDateTime;
            var events = await _outlook.RunAsync(o => o.Events(from, to, known, MaxEvents), ct);
            var listed = events.Select(e => e.Key).ToHashSet(StringComparer.Ordinal);

            await using var tx = (SqliteTransaction)await c.BeginTransactionAsync(ct);
            foreach (var gone in known.Keys.Where(k => !listed.Contains(k)))
            {
                await ExecAsync(c, tx, "DELETE FROM events WHERE key = $k", ("$k", gone));
                await ExecAsync(c, tx, "DELETE FROM skipped_events WHERE key = $k", ("$k", gone));
            }
            foreach (var e in events.Where(e => !e.Unchanged))
            {
                if (MailText.Marking(s.SkipMarkings, e.Subject, e.Location, e.Body, e.Categories) is not null)
                {
                    await ExecAsync(c, tx, "DELETE FROM events WHERE key = $k", ("$k", e.Key));
                    await ExecAsync(c, tx, "INSERT OR REPLACE INTO skipped_events(key, modified) VALUES ($k, $m)", ("$k", e.Key), ("$m", Unix(e.ModifiedUtc)));
                }
                else await UpsertEventAsync(c, tx, e);
            }
            await SetMetaAsync(c, "calendar_sync", DateTimeOffset.Now.ToString("O"), tx);
            await SetMetaAsync(c, "calendar_error", null, tx);
            await tx.CommitAsync(ct);
        }
        catch (Exception ex) when (ex is not OutlookUnavailableException and not OperationCanceledException)
        {
            await SetMetaAsync(c, "calendar_error", $"Couldn't read your calendar: {ex.Message}");
        }
    }

    private static async Task UpsertEventAsync(SqliteConnection c, SqliteTransaction tx, OutlookEvent e)
    {
        // An upsert keeps the event's id, so ids a bot was given stay good while the event is unchanged or edited.
        await ExecAsync(c, tx, """
            INSERT INTO events(key, entry_id, start_at, end_at, modified, all_day, subject, location, organizer, required, optional,
                addresses, body, categories, busy, response, recurring, meeting, cancelled, private, online)
            VALUES ($k, $e, $s, $end, $m, $ad, $subj, $loc, $org, $req, $opt, $addr, $body, $cat, $busy, $resp, $rec, $meet, $canc, $priv, $on)
            ON CONFLICT(key) DO UPDATE SET entry_id = excluded.entry_id, start_at = excluded.start_at, end_at = excluded.end_at,
                modified = excluded.modified, all_day = excluded.all_day, subject = excluded.subject, location = excluded.location,
                organizer = excluded.organizer, required = excluded.required, optional = excluded.optional, addresses = excluded.addresses,
                body = excluded.body, categories = excluded.categories, busy = excluded.busy, response = excluded.response,
                recurring = excluded.recurring, meeting = excluded.meeting, cancelled = excluded.cancelled, private = excluded.private,
                online = excluded.online
            """,
            ("$k", e.Key), ("$e", e.EntryId), ("$s", Unix(e.StartUtc)), ("$end", Unix(e.EndUtc)), ("$m", Unix(e.ModifiedUtc)),
            ("$ad", e.AllDay ? 1 : 0), ("$subj", e.Subject), ("$loc", e.Location), ("$org", e.Organizer), ("$req", e.Required),
            ("$opt", e.Optional), ("$addr", e.Addresses), ("$body", e.Body), ("$cat", e.Categories), ("$busy", e.Busy),
            ("$resp", e.Response), ("$rec", e.Recurring ? 1 : 0), ("$meet", e.Meeting ? 1 : 0), ("$canc", e.Cancelled ? 1 : 0),
            ("$priv", e.Private ? 1 : 0), ("$on", e.Online ? 1 : 0));
        await ExecAsync(c, tx, "DELETE FROM skipped_events WHERE key = $k", ("$k", e.Key));
    }

    /// <summary>Drops what no longer belongs: mail older than the window, folders no longer indexed, newly marked mail.</summary>
    private async Task PurgeAsync(SqliteConnection c, DateTime since, IReadOnlyList<OutlookFolder> folders, IReadOnlyList<string> markings)
    {
        await using var tx = (SqliteTransaction)await c.BeginTransactionAsync();
        var cutoff = Unix(since);
        await ExecAsync(c, tx, "DELETE FROM mail_fts WHERE rowid IN (SELECT id FROM messages WHERE received < $t)", ("$t", cutoff));
        await ExecAsync(c, tx, "DELETE FROM messages WHERE received < $t", ("$t", cutoff));
        await ExecAsync(c, tx, "DELETE FROM skipped WHERE received < $t", ("$t", cutoff));

        var paths = folders.Select(f => f.Path).ToHashSet(StringComparer.Ordinal);
        var indexed = new List<string>();
        await using (var cmd = Cmd(c, tx, "SELECT DISTINCT folder FROM messages UNION SELECT DISTINCT folder FROM skipped"))
        await using (var r = await cmd.ExecuteReaderAsync())
            while (await r.ReadAsync()) indexed.Add(r.GetString(0));
        foreach (var gone in indexed.Where(p => !paths.Contains(p)))
        {
            await ExecAsync(c, tx, "DELETE FROM mail_fts WHERE rowid IN (SELECT id FROM messages WHERE folder = $f)", ("$f", gone));
            await ExecAsync(c, tx, "DELETE FROM messages WHERE folder = $f", ("$f", gone));
            await ExecAsync(c, tx, "DELETE FROM skipped WHERE folder = $f", ("$f", gone));
        }

        // The markings list changed: remove mail it now covers, and look again at mail it used to leave out.
        var key = MailText.MarkingsKey(markings);
        var removedMarked = false;
        if (await GetMetaAsync(c, "markings", tx) != key)
        {
            var candidates = new HashSet<long>();
            foreach (var m in markings.Select(m => m.Trim()).Where(m => m.Any(char.IsLetterOrDigit)))
            {
                await using (var cmd = Cmd(c, tx, "SELECT rowid FROM mail_fts WHERE mail_fts MATCH $q", ("$q", Phrase(m))))
                await using (var r = await cmd.ExecuteReaderAsync())
                    while (await r.ReadAsync()) candidates.Add(r.GetInt64(0));
                await using (var cmd = Cmd(c, tx, "SELECT id FROM messages WHERE labels LIKE $l ESCAPE '\\'", ("$l", $"%{Like(m)}%")))
                await using (var r = await cmd.ExecuteReaderAsync())
                    while (await r.ReadAsync()) candidates.Add(r.GetInt64(0));
            }
            foreach (var id in candidates)
            {
                await using var cmd = Cmd(c, tx, "SELECT subject, body, labels, attachments, categories FROM messages WHERE id = $id", ("$id", id));
                await using var r = await cmd.ExecuteReaderAsync();
                if (!await r.ReadAsync()) continue;
                var hit = MailText.Marking(markings, r.GetString(0), r.GetString(1), r.GetString(2), r.GetString(3).Replace('\n', ' '), r.GetString(4));
                await r.DisposeAsync();
                if (hit is not null)
                {
                    await DeleteAsync(c, tx, id);
                    removedMarked = true;
                }
            }
            await ExecAsync(c, tx, "DELETE FROM skipped");

            // Calendar events: few enough to check each one.
            var markedEvents = new List<long>();
            await using (var cmd = Cmd(c, tx, "SELECT id, subject, location, body, categories FROM events"))
            await using (var r = await cmd.ExecuteReaderAsync())
                while (await r.ReadAsync())
                    if (MailText.Marking(markings, r.GetString(1), r.GetString(2), r.GetString(3), r.GetString(4)) is not null)
                        markedEvents.Add(r.GetInt64(0));
            foreach (var id in markedEvents) await ExecAsync(c, tx, "DELETE FROM events WHERE id = $id", ("$id", id));
            await ExecAsync(c, tx, "DELETE FROM skipped_events");
            await SetMetaAsync(c, "markings", key, tx);
        }
        await tx.CommitAsync();
        // Full-text deletes only mark words as gone until segments merge: merge now, so nothing of newly marked mail
        // stays in the file (secure_delete zeroes the pages that are freed).
        if (removedMarked) await ExecAsync(c, null, "INSERT INTO mail_fts(mail_fts) VALUES('optimize')");
    }

    private static async Task UpsertAsync(SqliteConnection c, SqliteTransaction tx, OutlookFolder f, OutlookListing l, OutlookMessage m)
    {
        var (own, quoted) = MailText.Split(m.Body);
        var attachments = string.Join('\n', m.Attachments);
        var values = new (string, object?)[]
        {
            ("$e", l.EntryId), ("$s", f.StoreId), ("$f", f.Path), ("$sent", f.Sent ? 1 : 0), ("$r", Unix(m.ReceivedUtc)), ("$m", Unix(l.ModifiedUtc)),
            ("$fn", m.FromName), ("$fa", m.FromAddress), ("$to", m.To), ("$cc", m.Cc), ("$ra", m.RecipientAddresses), ("$subj", m.Subject),
            ("$topic", MailText.Topic(m.Subject)), ("$body", m.Body), ("$p", m.Protected ? 1 : 0), ("$a", attachments),
            ("$conv", m.ConversationId), ("$u", m.Unread ? 1 : 0), ("$i", m.Importance), ("$cat", m.Categories), ("$l", m.Labels),
        };
        long id;
        if (await IdOfAsync(c, tx, l.EntryId) is { } existing)
        {
            id = existing;
            await ExecAsync(c, tx, """
                UPDATE messages SET store_id=$s, folder=$f, sent=$sent, received=$r, modified=$m, from_name=$fn, from_address=$fa, to_line=$to,
                    cc_line=$cc, recipients=$ra, subject=$subj, topic=$topic, body=$body, protected=$p, attachments=$a, conversation=$conv,
                    unread=$u, importance=$i, categories=$cat, labels=$l
                WHERE id = $id
                """, [.. values, ("$id", id)]);
            await ExecAsync(c, tx, "DELETE FROM mail_fts WHERE rowid = $id", ("$id", id));
        }
        else
        {
            await using var cmd = Cmd(c, tx, """
                INSERT INTO messages(entry_id, store_id, folder, sent, received, modified, from_name, from_address, to_line, cc_line, recipients,
                    subject, topic, body, protected, attachments, conversation, unread, importance, categories, labels)
                VALUES ($e, $s, $f, $sent, $r, $m, $fn, $fa, $to, $cc, $ra, $subj, $topic, $body, $p, $a, $conv, $u, $i, $cat, $l)
                RETURNING id
                """, values);
            id = Convert.ToInt64(await cmd.ExecuteScalarAsync());
        }
        await ExecAsync(c, tx, "INSERT INTO mail_fts(rowid, subject, people, body, quoted, other) VALUES ($id, $subj, $people, $own, $quoted, $other)",
            ("$id", id), ("$subj", m.Subject), ("$people", $"{m.FromName} {m.FromAddress} {m.To} {m.Cc} {m.RecipientAddresses}"),
            ("$own", own), ("$quoted", quoted), ("$other", $"{attachments.Replace('\n', ' ')} {m.Categories}"));
        await ExecAsync(c, tx, "DELETE FROM skipped WHERE entry_id = $e", ("$e", l.EntryId));
    }

    private static async Task<long?> IdOfAsync(SqliteConnection c, SqliteTransaction tx, string entryId)
    {
        await using var cmd = Cmd(c, tx, "SELECT id FROM messages WHERE entry_id = $e", ("$e", entryId));
        return await cmd.ExecuteScalarAsync() is { } v and not DBNull ? Convert.ToInt64(v) : null;
    }

    private static async Task DeleteAsync(SqliteConnection c, SqliteTransaction tx, long id)
    {
        await ExecAsync(c, tx, "DELETE FROM mail_fts WHERE rowid = $id", ("$id", id));
        await ExecAsync(c, tx, "DELETE FROM messages WHERE id = $id", ("$id", id));
    }

    /// <summary>
    /// Deletes everything Hearth copied from Outlook: the tables are dropped (secure_delete zeroes their pages) and the
    /// file is compacted. They're made again, empty, the next time the index is used.
    /// </summary>
    public async Task ClearAsync()
    {
        await _syncLock.WaitAsync();
        try
        {
            if (!File.Exists(DatabasePath)) return;
            await using var c = await OpenAsync();
            await ExecAsync(c, null, "DROP TABLE IF EXISTS mail_fts; DROP TABLE IF EXISTS messages; DROP TABLE IF EXISTS skipped; " +
                "DROP TABLE IF EXISTS events; DROP TABLE IF EXISTS skipped_events; DROP TABLE IF EXISTS meta;");
            await ExecAsync(c, null, "VACUUM;");
            _ready = false;
        }
        finally
        {
            _syncLock.Release();
            Changed?.Invoke();
        }
    }

    // ------------------------------------------------------------------ reading

    public async Task<MailIndexStatus> StatusAsync()
    {
        if (!File.Exists(DatabasePath)) return new MailIndexStatus(0, 0, null, null, null);
        await using var c = await OpenAsync();
        int messages, leftOut;
        long? oldest;
        await using (var cmd = Cmd(c, null, "SELECT COUNT(*), MIN(received) FROM messages"))
        await using (var r = await cmd.ExecuteReaderAsync())
        {
            await r.ReadAsync();
            messages = r.GetInt32(0);
            oldest = r.IsDBNull(1) ? null : r.GetInt64(1);
        }
        await using (var cmd = Cmd(c, null, "SELECT COUNT(*) FROM skipped")) leftOut = Convert.ToInt32(await cmd.ExecuteScalarAsync());
        int events;
        await using (var cmd = Cmd(c, null, "SELECT COUNT(*) FROM events")) events = Convert.ToInt32(await cmd.ExecuteScalarAsync());
        return new MailIndexStatus(messages, leftOut, oldest is { } o ? FromUnix(o) : null, await MetaTimeAsync(c, "last_sync"),
            await GetMetaAsync(c, "error"), events, await MetaTimeAsync(c, "calendar_sync"), await GetMetaAsync(c, "calendar_error"));
    }

    private static async Task<DateTimeOffset?> MetaTimeAsync(SqliteConnection c, string key) =>
        await GetMetaAsync(c, key) is { } v && DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? t : null;

    /// <summary>
    /// Events overlapping <paramref name="from"/>–<paramref name="to"/>, by start. Each of <paramref name="words"/>
    /// must be in the subject, location, people, notes or categories.
    /// </summary>
    public async Task<List<EventRecord>> EventsAsync(DateTimeOffset from, DateTimeOffset to, string? words = null, int max = 100, CancellationToken ct = default)
    {
        if (!File.Exists(DatabasePath)) return [];
        var where = new List<string> { "e.start_at < $to", "(e.end_at > $from OR (e.end_at = e.start_at AND e.start_at >= $from))" };
        var args = new List<(string, object?)> { ("$from", from.ToUnixTimeSeconds()), ("$to", to.ToUnixTimeSeconds()) };
        var i = 0;
        foreach (var term in Terms(words).Where(t => !EventStop.Contains(t)))
        {
            var name = $"$w{i++}";
            where.Add("(" + string.Join(" OR ", new[] { "subject", "location", "organizer", "required", "optional", "addresses", "body", "categories" }
                .Select(col => $"e.{col} LIKE {name} ESCAPE '\\'")) + ")");
            args.Add((name, $"%{Like(term)}%"));
        }
        await using var c = await OpenAsync();
        await using var cmd = Cmd(c, null, $"SELECT {EventColumns} FROM events e WHERE {string.Join(" AND ", where)} ORDER BY e.start_at, e.id LIMIT $max",
            [.. args, ("$max", Math.Clamp(max, 1, 500))]);
        var list = new List<EventRecord>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(Event(r));
        return list;
    }

    public async Task<EventRecord?> GetEventAsync(long id)
    {
        if (!File.Exists(DatabasePath)) return null;
        await using var c = await OpenAsync();
        await using var cmd = Cmd(c, null, $"SELECT {EventColumns} FROM events e WHERE e.id = $id", ("$id", id));
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? Event(r) : null;
    }

    /// <summary>Words that describe calendar entries in general, so they don't have to appear in one.</summary>
    private static readonly HashSet<string> EventStop = new(StringComparer.OrdinalIgnoreCase)
    {
        "meeting", "meetings", "event", "events", "appointment", "appointments", "calendar", "call", "calls",
    };

    private const string EventColumns = "e.id, e.start_at, e.end_at, e.all_day, e.subject, e.location, e.organizer, e.required, e.optional, " +
        "e.body, e.categories, e.busy, e.response, e.recurring, e.meeting, e.cancelled, e.private, e.online, e.addresses";

    private static EventRecord Event(SqliteDataReader r) => new(
        r.GetInt64(0), FromUnix(r.GetInt64(1)), FromUnix(r.GetInt64(2)), r.GetInt64(3) != 0, r.GetString(4), r.GetString(5), r.GetString(6),
        r.GetString(7), r.GetString(8), r.GetString(9), r.GetString(10), r.GetInt32(11), r.GetInt32(12), r.GetInt64(13) != 0,
        r.GetInt64(14) != 0, r.GetInt64(15) != 0, r.GetInt64(16) != 0, r.GetInt64(17) != 0, r.GetString(18));

    public async Task<MailRecord?> GetAsync(long id)
    {
        if (!File.Exists(DatabasePath)) return null;
        await using var c = await OpenAsync();
        await using var cmd = Cmd(c, null, $"SELECT {Columns} FROM messages m WHERE m.id = $id", ("$id", id));
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? Record(r) : null;
    }

    /// <summary>Where an indexed email is in Outlook (to reply to it); null when it isn't indexed.</summary>
    public async Task<(string EntryId, string StoreId)?> LocateAsync(long id)
    {
        if (!File.Exists(DatabasePath)) return null;
        await using var c = await OpenAsync();
        await using var cmd = Cmd(c, null, "SELECT entry_id, store_id FROM messages WHERE id = $id", ("$id", id));
        await using var r = await cmd.ExecuteReaderAsync();
        return await r.ReadAsync() ? (r.GetString(0), r.GetString(1)) : null;
    }

    /// <summary>Saves a draft in Outlook's Drafts folder (never sends). Outlook must be open.</summary>
    public Task<OutlookSavedDraft> SaveDraftAsync(OutlookDraft draft, CancellationToken ct) =>
        _outlook.RunAsync(o => o.SaveDraft(draft), ct);

    /// <summary>The indexed messages of <paramref name="mail"/>'s conversation, oldest first.</summary>
    public async Task<List<MailRecord>> ThreadAsync(MailRecord mail, int max = 25)
    {
        await using var c = await OpenAsync();
        var topic = MailText.Topic(mail.Subject);
        await using var cmd = mail.ConversationId.Length > 0
            ? Cmd(c, null, $"SELECT {Columns} FROM messages m WHERE m.conversation = $c ORDER BY m.received DESC LIMIT $n", ("$c", mail.ConversationId), ("$n", max))
            : Cmd(c, null, $"SELECT {Columns} FROM messages m WHERE m.topic = $t AND m.topic <> '' ORDER BY m.received DESC LIMIT $n", ("$t", topic), ("$n", max));
        var list = new List<MailRecord>();
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) list.Add(Record(r));
        if (list.All(m => m.Id != mail.Id)) list.Add(mail);
        return list.OrderBy(m => m.When).ToList();
    }

    public async Task<List<MailHit>> SearchAsync(MailQuery q, CancellationToken ct = default)
    {
        if (!File.Exists(DatabasePath)) return [];
        var max = Math.Clamp(q.Max, 1, 50);
        var where = new List<string>();
        var args = new List<(string, object?)>();
        void Contains(string? value, string name, params string[] columns)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            where.Add("(" + string.Join(" OR ", columns.Select(col => $"{col} LIKE {name} ESCAPE '\\'")) + ")");
            args.Add((name, $"%{Like(value.Trim())}%"));
        }
        Contains(q.From, "$from", "m.from_name", "m.from_address");
        Contains(q.To, "$to", "m.to_line", "m.cc_line", "m.recipients");
        Contains(q.Subject, "$subject", "m.subject");
        Contains(q.Folder, "$folder", "m.folder");
        if (q.After is { } after) { where.Add("m.received >= $after"); args.Add(("$after", after.ToUnixTimeSeconds())); }
        if (q.Before is { } before) { where.Add("m.received < $before"); args.Add(("$before", before.ToUnixTimeSeconds())); }
        if (q.UnreadOnly) where.Add("m.unread = 1");
        if (q.WithAttachments) where.Add("m.attachments <> ''");
        if (q.Sent is { } sent) where.Add(sent ? "m.sent = 1" : "m.sent = 0");
        var filter = where.Count == 0 ? "" : " AND " + string.Join(" AND ", where);

        await using var c = await OpenAsync();
        var terms = Terms(q.Words);
        var found = new List<(MailRecord mail, double rank)>();
        if (terms.Count == 0)
        {
            await using var cmd = Cmd(c, null, $"SELECT {Columns}, 0 FROM messages m WHERE 1 = 1{filter} ORDER BY m.received DESC LIMIT $max",
                [.. args, ("$max", max)]);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct)) found.Add((Record(r), 0));
        }
        else
        {
            // Every word first; when nothing has them all, any of them.
            foreach (var join in q.AllWords ? new[] { " " } : new[] { " ", " OR " })
            {
                var match = string.Join(join, terms.Select(Phrase));
                await using var cmd = Cmd(c, null, $"""
                    SELECT {Columns}, bm25(mail_fts, 6.0, 3.0, 1.0, 0.3, 1.0) FROM mail_fts JOIN messages m ON m.id = mail_fts.rowid
                    WHERE mail_fts MATCH $match{filter} ORDER BY 22 LIMIT 300
                    """, [.. args, ("$match", match)]);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) found.Add((Record(r), r.GetDouble(21)));
                if (found.Count > 0 || terms.Count == 1) break;
            }
        }

        var now = DateTimeOffset.Now;
        var ordered = q.Newest || terms.Count == 0
            ? found.OrderByDescending(f => f.mail.When)
            : found.OrderByDescending(f => -f.rank / (1 + Math.Max(0, (now - f.mail.When).TotalDays) / 365));
        var lower = terms.Select(t => t.ToLowerInvariant()).ToList();
        return ordered.Take(max).Select(f => new MailHit(f.mail, ChatHistoryIndex.Snippet(Own(f.mail), lower, 260))).ToList();
    }

    private static string Own(MailRecord m) =>
        m.Protected ? "(Encrypted or rights-protected: open it in Outlook to read it.)" : MailText.Split(m.Body).own;

    private const string Columns = "m.id, m.folder, m.sent, m.received, m.from_name, m.from_address, m.to_line, m.cc_line, m.subject, m.body, " +
        "m.protected, m.attachments, m.conversation, m.unread, m.importance, m.categories, m.labels, m.recipients, m.topic, m.store_id, m.entry_id";

    private static MailRecord Record(SqliteDataReader r) => new(
        r.GetInt64(0), r.GetString(1), r.GetInt64(2) != 0, FromUnix(r.GetInt64(3)), r.GetString(4), r.GetString(5), r.GetString(6),
        r.GetString(7), r.GetString(8), r.GetString(9), r.GetInt64(10) != 0,
        r.GetString(11).Split('\n', StringSplitOptions.RemoveEmptyEntries), r.GetString(12), r.GetInt64(13) != 0, r.GetInt32(14),
        r.GetString(15), r.GetString(16));

    // ------------------------------------------------------------------ helpers

    private static readonly HashSet<string> Stop = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "a", "an", "and", "or", "of", "to", "in", "on", "for", "is", "are", "was", "be", "it", "this", "that", "with", "as", "at",
        "by", "from", "about", "any", "my", "me", "i", "email", "emails", "mail", "message", "messages",
    };

    /// <summary>Search words and "quoted phrases" (stop words dropped).</summary>
    public static List<string> Terms(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        return Term().Matches(text).Select(m => m.Value.Trim('"').Trim())
            .Where(t => t.Length > 0 && t.Any(char.IsLetterOrDigit) && !Stop.Contains(t))
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToList();
    }

    /// <summary>A term as an FTS5 string (so nothing the user or a bot types is read as query syntax).</summary>
    private static string Phrase(string term) => "\"" + term.Replace("\"", " ") + "\"";

    public static string Like(string value) => value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");

    private static long Unix(DateTime utc) => new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds();
    private static DateTimeOffset FromUnix(long s) => DateTimeOffset.FromUnixTimeSeconds(s).ToLocalTime();

    private async Task<SqliteConnection> OpenAsync()
    {
        await InitAsync();
        var c = new SqliteConnection(ConnectionString);
        await c.OpenAsync();
        await ExecAsync(c, null, "PRAGMA secure_delete = ON;"); // deleted mail is overwritten, not left in free pages
        return c;
    }

    private async Task InitAsync()
    {
        if (_ready) return;
        await _initLock.WaitAsync();
        try
        {
            if (_ready) return;
            Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
            await using var c = new SqliteConnection(ConnectionString);
            await c.OpenAsync();
            await ExecAsync(c, null, """
                CREATE TABLE IF NOT EXISTS messages(
                    id INTEGER PRIMARY KEY, entry_id TEXT NOT NULL UNIQUE, store_id TEXT NOT NULL, folder TEXT NOT NULL, sent INTEGER NOT NULL,
                    received INTEGER NOT NULL, modified INTEGER NOT NULL, from_name TEXT NOT NULL, from_address TEXT NOT NULL,
                    to_line TEXT NOT NULL, cc_line TEXT NOT NULL, recipients TEXT NOT NULL, subject TEXT NOT NULL, topic TEXT NOT NULL,
                    body TEXT NOT NULL, protected INTEGER NOT NULL, attachments TEXT NOT NULL, conversation TEXT NOT NULL,
                    unread INTEGER NOT NULL, importance INTEGER NOT NULL, categories TEXT NOT NULL, labels TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS ix_messages_received ON messages(received);
                CREATE INDEX IF NOT EXISTS ix_messages_folder ON messages(folder);
                CREATE INDEX IF NOT EXISTS ix_messages_conversation ON messages(conversation);
                CREATE INDEX IF NOT EXISTS ix_messages_topic ON messages(topic);
                CREATE VIRTUAL TABLE IF NOT EXISTS mail_fts USING fts5(subject, people, body, quoted, other, tokenize='porter unicode61');
                CREATE TABLE IF NOT EXISTS skipped(entry_id TEXT PRIMARY KEY, folder TEXT NOT NULL, received INTEGER NOT NULL, modified INTEGER NOT NULL);
                CREATE TABLE IF NOT EXISTS events(
                    id INTEGER PRIMARY KEY, key TEXT NOT NULL UNIQUE, entry_id TEXT NOT NULL, start_at INTEGER NOT NULL, end_at INTEGER NOT NULL,
                    modified INTEGER NOT NULL, all_day INTEGER NOT NULL, subject TEXT NOT NULL, location TEXT NOT NULL, organizer TEXT NOT NULL,
                    required TEXT NOT NULL, optional TEXT NOT NULL, addresses TEXT NOT NULL, body TEXT NOT NULL, categories TEXT NOT NULL,
                    busy INTEGER NOT NULL, response INTEGER NOT NULL, recurring INTEGER NOT NULL, meeting INTEGER NOT NULL,
                    cancelled INTEGER NOT NULL, private INTEGER NOT NULL, online INTEGER NOT NULL);
                CREATE INDEX IF NOT EXISTS ix_events_start ON events(start_at);
                CREATE TABLE IF NOT EXISTS skipped_events(key TEXT PRIMARY KEY, modified INTEGER NOT NULL);
                CREATE TABLE IF NOT EXISTS meta(key TEXT PRIMARY KEY, value TEXT);
                """);
            _ready = true;
        }
        finally { _initLock.Release(); }
    }

    private static async Task<string?> GetMetaAsync(SqliteConnection c, string key, SqliteTransaction? tx = null)
    {
        await using var cmd = Cmd(c, tx, "SELECT value FROM meta WHERE key = $k", ("$k", key));
        return await cmd.ExecuteScalarAsync() as string;
    }

    private static Task SetMetaAsync(SqliteConnection c, string key, string? value, SqliteTransaction? tx = null) => value is null
        ? ExecAsync(c, tx, "DELETE FROM meta WHERE key = $k", ("$k", key))
        : ExecAsync(c, tx, "INSERT OR REPLACE INTO meta(key, value) VALUES ($k, $v)", ("$k", key), ("$v", value));

    private static async Task ExecAsync(SqliteConnection c, SqliteTransaction? tx, string sql, params (string name, object? value)[] args)
    {
        await using var cmd = Cmd(c, tx, sql, args);
        await cmd.ExecuteNonQueryAsync();
    }

    private static SqliteCommand Cmd(SqliteConnection c, SqliteTransaction? tx, string sql, params (string name, object? value)[] args)
    {
        var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        cmd.Transaction = tx;
        foreach (var (n, v) in args) cmd.Parameters.AddWithValue(n, v ?? DBNull.Value);
        return cmd;
    }

    public void Dispose() => _timer?.Dispose();

    [GeneratedRegex(@"""[^""]+""|[\p{L}\p{N}][\p{L}\p{N}'@._\-+]*")] private static partial Regex Term();
}
