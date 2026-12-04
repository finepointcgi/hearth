using System.Text;
using System.Text.Json.Nodes;
using Hearth.Core.Models;
using Hearth.Core.Services;
using Hearth.Core.Services.Mail;
using Hearth.Core.Tools;

namespace Hearth.Core.Tests;

/// <summary>Indexing email from Outlook (classic), searching it, and keeping marked mail out.</summary>
public sealed class OutlookMailTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("hearth-outlook-").FullName;
    private readonly FakeOutlook _outlook = new();
    private readonly SettingsStore _settings;
    private readonly OutlookMailIndex _index;

    public OutlookMailTests()
    {
        var paths = new Paths(_dir);
        _settings = new SettingsStore(paths);
        _index = new OutlookMailIndex(paths, _settings, _outlook);
    }

    public void Dispose()
    {
        _index.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    private sealed class Paths(string dir) : IAppPaths { public string DataDirectory => dir; }

    /// <summary>Outlook with folders of messages in memory.</summary>
    private sealed class FakeOutlook : IOutlookClassic, IOutlookSession
    {
        public bool Open = true;
        public bool Refuse;
        public int Reads;
        public readonly Dictionary<string, List<OutlookMessage>> Mail = new()
        {
            ["Inbox"] = [], ["Inbox/Projects"] = [], ["Sent Items"] = [], ["Archive"] = [],
        };

        public string? Problem() => null;
        public bool IsRunning => Open;

        public Task<T> RunAsync<T>(Func<IOutlookSession, T> work, CancellationToken ct)
        {
            if (!Open) return Task.FromException<T>(new OutlookUnavailableException("Outlook isn't open."));
            try { return Task.FromResult(work(this)); }
            catch (Exception ex) { return Task.FromException<T>(ex); }
        }

        public IReadOnlyList<OutlookFolder> Folders(OutlookMailScope scope) => Mail.Keys
            .Where(k => scope == OutlookMailScope.AllMail || k.StartsWith("Inbox") || k == "Sent Items")
            .Select(k => new OutlookFolder(k, "store", "folder:" + k, Sent: k == "Sent Items")).ToList();

        public IReadOnlyList<OutlookListing> List(OutlookFolder folder, DateTime sinceUtc, int max) => Mail[folder.Path]
            .Where(m => m.ReceivedUtc >= sinceUtc).OrderByDescending(m => m.ReceivedUtc).Take(max)
            .Select(m => new OutlookListing(m.EntryId, m.ReceivedUtc, m.ModifiedUtc, m.Unread)).ToList();

        public readonly List<OutlookEvent> Calendar = [];

        public IReadOnlyList<OutlookEvent> Events(DateTime fromUtc, DateTime toUtc, IReadOnlyDictionary<string, DateTime> known, int max) =>
            Calendar.Where(e => e.StartUtc < toUtc && e.EndUtc > fromUtc).OrderBy(e => e.StartUtc).Take(max).ToList();

        public OutlookMessage? Read(OutlookFolder folder, string entryId)
        {
            Reads++;
            if (Refuse) throw new OutlookUnavailableException("Outlook didn't let Hearth read your mail.", denied: true);
            return Mail[folder.Path].FirstOrDefault(m => m.EntryId == entryId);
        }
    }

    private static int _ids;

    private static OutlookMessage Msg(string subject, string body = "", string from = "Anna Lee", string address = "anna@acme.com",
        double daysAgo = 1, bool unread = false, string to = "Pat", string[]? attachments = null, string conversation = "",
        string labels = "", bool isProtected = false, string? id = null)
    {
        var when = DateTime.UtcNow.AddDays(-daysAgo);
        return new OutlookMessage
        {
            EntryId = id ?? $"E{Interlocked.Increment(ref _ids):D6}", ReceivedUtc = when, ModifiedUtc = when, FromName = from, FromAddress = address,
            To = to, RecipientAddresses = "pat@company.example", Subject = subject, Body = body, Unread = unread,
            Attachments = attachments ?? [], ConversationId = conversation, Labels = labels, Protected = isProtected,
        };
    }

    private async Task EnableAsync(Action<OutlookMailSettings>? change = null)
    {
        var s = await _settings.GetAsync();
        s.OutlookMail.Enabled = true;
        change?.Invoke(s.OutlookMail);
        await _settings.SaveAsync(s);
    }

    private static ToolContext Ctx(AppSettings s) =>
        new() { Conversation = new Conversation(), Reply = new ChatMessage(), Settings = s, Client = null!, Model = "m" };

    private string DatabaseText() => Encoding.UTF8.GetString(File.ReadAllBytes(_index.DatabasePath));

    // ------------------------------------------------------------------ indexing

    [Fact]
    public async Task NewMailIsIndexedAndFoundByWordsAndFilters()
    {
        _outlook.Mail["Inbox"].AddRange(
        [
            Msg("Fixture schedule for the Apollo build", "The fixture schedule slips a week because the vendor is late."),
            Msg("Lunch on Friday?", "Pizza or tacos?", from: "Bob Stone", address: "bob@acme.com", daysAgo: 3, unread: true),
            Msg("Old news", "From long ago", daysAgo: 400),
        ]);
        _outlook.Mail["Inbox/Projects"].Add(Msg("Torque values", "Updated torque table attached.", attachments: ["Torque table.xlsx"], daysAgo: 10));
        _outlook.Mail["Sent Items"].Add(Msg("Re: Fixture schedule", "Thanks, I'll tell the team.", from: "Pat", address: "pat@company.example", to: "Anna Lee"));
        await EnableAsync();

        Assert.Null(await _index.SyncAsync());
        var status = await _index.StatusAsync();
        Assert.Equal(4, status.Messages); // the 400-day-old one is outside the year
        Assert.NotNull(status.LastSync);

        var hits = await _index.SearchAsync(MailQuery.Parse("fixture schedule"));
        Assert.Equal(["Fixture schedule for the Apollo build", "Re: Fixture schedule"], hits.Select(h => h.Mail.Subject).Order());
        Assert.Contains("slips a week", hits.Single(h => h.Mail.Subject.StartsWith("Fixture")).Snippet);

        Assert.Equal(["Lunch on Friday?"], (await _index.SearchAsync(MailQuery.Parse("from:bob"))).Select(h => h.Mail.Subject));
        Assert.Equal(["Lunch on Friday?"], (await _index.SearchAsync(MailQuery.Parse("is:unread"))).Select(h => h.Mail.Subject));
        Assert.Equal(["Torque values"], (await _index.SearchAsync(MailQuery.Parse("has:attachment"))).Select(h => h.Mail.Subject));
        Assert.Equal(["Torque values"], (await _index.SearchAsync(MailQuery.Parse("folder:projects"))).Select(h => h.Mail.Subject));
        Assert.Equal(["Torque values"], (await _index.SearchAsync(MailQuery.Parse("torque table"))).Select(h => h.Mail.Subject)); // attachment name
        var sent = Assert.Single(await _index.SearchAsync(MailQuery.Parse("in:sent")));
        Assert.True(sent.Mail.Sent);
        Assert.Equal(["Lunch on Friday?"], (await _index.SearchAsync(MailQuery.Parse($"after:{DateTime.Now.AddDays(-5):yyyy-MM-dd} before:{DateTime.Now.AddDays(-2):yyyy-MM-dd}"))).Select(h => h.Mail.Subject));
        // Every word first, then any: "apollo pizza" has no message with both.
        Assert.Equal(2, (await _index.SearchAsync(MailQuery.Parse("apollo pizza"))).Count);
        // Text that looks like search syntax is just words.
        Assert.Empty(await _index.SearchAsync(MailQuery.Parse("\"NEAR(\" OR * ^")));
    }

    [Fact]
    public async Task ChangesInOutlookAreFollowedWithoutRereadingEverything()
    {
        var keep = Msg("Keep me", "Still here");
        var change = Msg("Draft budget", "First version");
        var remove = Msg("Delete me", "Going away");
        _outlook.Mail["Inbox"].AddRange([keep, change, remove]);
        await EnableAsync();
        await _index.SyncAsync();
        Assert.Equal(3, _outlook.Reads);

        // Deleted, edited (a later modified time), marked unread (same modified time), and a new arrival.
        _outlook.Mail["Inbox"].Clear();
        _outlook.Mail["Inbox"].AddRange(
        [
            new OutlookMessage { EntryId = change.EntryId, ReceivedUtc = change.ReceivedUtc, ModifiedUtc = change.ModifiedUtc.AddMinutes(5), Subject = "Final budget", Body = "Second version", FromName = "Anna Lee" },
            new OutlookMessage { EntryId = keep.EntryId, ReceivedUtc = keep.ReceivedUtc, ModifiedUtc = keep.ModifiedUtc, Subject = keep.Subject, Body = keep.Body, FromName = "Anna Lee", Unread = true },
            Msg("Brand new", "Just arrived", daysAgo: 0),
        ]);
        await _index.SyncAsync();

        Assert.Equal(5, _outlook.Reads); // only the changed one and the new one were opened
        var all = await _index.SearchAsync(new MailQuery { Max = 20 });
        Assert.Equal(["Brand new", "Final budget", "Keep me"], all.Select(h => h.Mail.Subject).Order());
        Assert.True(all.Single(h => h.Mail.Subject == "Keep me").Mail.Unread); // read state follows the listing
        Assert.Empty(await _index.SearchAsync(MailQuery.Parse("going away")));
    }

    [Fact]
    public async Task FoldersAndTheWindowCanShrink()
    {
        _outlook.Mail["Inbox"].Add(Msg("Recent", "new", daysAgo: 2));
        _outlook.Mail["Inbox"].Add(Msg("Older", "old", daysAgo: 60));
        _outlook.Mail["Archive"].Add(Msg("Archived", "kept elsewhere", daysAgo: 5));
        await EnableAsync(o => o.Folders = OutlookMailScope.AllMail);
        await _index.SyncAsync();
        Assert.Equal(3, (await _index.StatusAsync()).Messages);

        await EnableAsync(o => { o.Folders = OutlookMailScope.InboxAndSent; o.Days = 30; });
        await _index.SyncAsync();
        Assert.Equal(["Recent"], (await _index.SearchAsync(new MailQuery())).Select(h => h.Mail.Subject));
    }

    // ------------------------------------------------------------------ marked mail

    [Fact]
    public async Task MarkedMailIsNeverCopiedAndGoesWhenTheListGrows()
    {
        _outlook.Mail["Inbox"].AddRange(
        [
            Msg("Bracket drawing", "CUI\n\nqqzebrafish42 tolerances attached\n\nCUI"),
            Msg("ITAR: test plan", "See attached."),
            Msg("Specs", "See attached.", attachments: ["Drawing_ITAR_rev2.pdf"]),
            Msg("Board deck", "Numbers inside.", labels: "Highly Confidential"),
            Msg("Apollo kickoff", "qqheron77 agenda for Monday"),
            Msg("Circuit review", "Circuits look fine."), // "cui" inside a word isn't a marking
        ]);
        await EnableAsync(o => o.SkipMarkings = ["CUI", "ITAR", "Highly Confidential"]);
        await _index.SyncAsync();

        var status = await _index.StatusAsync();
        Assert.Equal(2, status.Messages);
        Assert.Equal(4, status.LeftOut);
        Assert.DoesNotContain("qqzebrafish42", DatabaseText());
        var reads = _outlook.Reads;
        await _index.SyncAsync();
        Assert.Equal(reads, _outlook.Reads); // left-out mail isn't opened again

        // Taking ITAR off the list lets those two in; adding Apollo removes that message, words and all.
        Assert.Contains("qqheron77", DatabaseText());
        await EnableAsync(o => o.SkipMarkings = ["CUI", "Highly Confidential", "Apollo"]);
        await _index.SyncAsync();
        var subjects = (await _index.SearchAsync(new MailQuery { Max = 20 })).Select(h => h.Mail.Subject).Order().ToList();
        Assert.Equal(["Circuit review", "ITAR: test plan", "Specs"], subjects);
        Assert.DoesNotContain("qqheron77", DatabaseText());
    }

    [Fact]
    public void MarkingsMatchWholeWordsOnly()
    {
        string[] list = ["CUI", "Controlled Unclassified", "ITAR"];
        Assert.Equal("CUI", MailText.Marking(list, "CUI//SP-CTI"));
        Assert.Equal("CUI", MailText.Marking(list, "(cui) portion marked"));
        Assert.Equal("Controlled Unclassified", MailText.Marking(list, "This is Controlled\n   Unclassified Information"));
        Assert.Equal("ITAR", MailText.Marking(list, "Drawing_ITAR.pdf"));
        Assert.Null(MailText.Marking(list, "Circuit board", "Guitars", "Security"));
        Assert.Null(MailText.Marking([], "CUI"));
        Assert.Equal(MailText.MarkingsKey(["ITAR", " cui "]), MailText.MarkingsKey(["CUI", "itar", ""]));
    }

    [Fact]
    public async Task DeletingTheIndexLeavesNothingBehind()
    {
        _outlook.Mail["Inbox"].Add(Msg("Supplier quote", "qqosprey55 unit price"));
        await EnableAsync();
        await _index.SyncAsync();
        Assert.Contains("qqosprey55", DatabaseText());

        await _index.ClearAsync();
        Assert.DoesNotContain("qqosprey55", DatabaseText());
        var status = await _index.StatusAsync();
        Assert.Equal(0, status.Messages);
        Assert.Null(status.LastSync);
        Assert.Empty(await _index.SearchAsync(MailQuery.Parse("supplier")));
    }

    // ------------------------------------------------------------------ Outlook closed or refusing

    [Fact]
    public async Task HearthNeverStartsOutlookAndStopsAskingWhenRefused()
    {
        _outlook.Mail["Inbox"].Add(Msg("Hello", "Hi"));
        await EnableAsync();
        _outlook.Open = false;
        Assert.Contains("Open Outlook", await _index.SyncAsync());
        Assert.Equal(0, _outlook.Reads);

        _outlook.Open = true;
        _outlook.Refuse = true;
        Assert.Contains("didn't let Hearth", await _index.SyncAsync());
        Assert.Contains("didn't let Hearth", (await _index.StatusAsync()).Error);
        var reads = _outlook.Reads;
        await _index.RefreshAsync(TimeSpan.FromSeconds(5), default); // background checks wait for the person
        Assert.Equal(reads, _outlook.Reads);

        _outlook.Refuse = false;
        Assert.Null(await _index.SyncAsync(manual: true));
        Assert.Null((await _index.StatusAsync()).Error);
        Assert.Equal(1, (await _index.StatusAsync()).Messages);
    }

    // ------------------------------------------------------------------ text

    [Fact]
    public void RepliesAreSplitFromTheirQuotedHistory()
    {
        var outlook = "Sounds good, ship it.\n\nFrom: Anna Lee <anna@acme.com>\nSent: Monday, November 3, 2026 9:00 AM\nTo: Pat\nSubject: Ship?\n\nReady?";
        Assert.Equal("Sounds good, ship it.", MailText.Split(outlook).own);
        Assert.StartsWith("From: Anna Lee", MailText.Split(outlook).quoted);
        Assert.Equal("Yes.", MailText.Split("Yes.\n\nOn Mon, Nov 3, 2026 at 9:00 AM Anna Lee <anna@acme.com>\nwrote:\n> Ready?").own);
        Assert.Equal("Agreed.", MailText.Split("Agreed.\n________________________________\nFrom: Bob\nSent: today").own);
        // A forward with no note of its own keeps everything.
        var forward = "From: Bob\nSent: Tuesday\nSubject: Specs\n\nThe specs.";
        Assert.Equal(forward, MailText.Split(forward).own);
        // "From:" in ordinary text isn't a header.
        Assert.Equal("From: the team, thanks.\nMore text.", MailText.Split("From: the team, thanks.\nMore text.").own);
    }

    [Fact]
    public void BodiesAreTidied()
    {
        var body = "Click here<https://nam12.safelinks.protection.outlook.com/?url=https%3A%2F%2Fexample.com&data=05%7C02>\r\n\r\n\r\n\r\n" +
                   "Mail anna@acme.com<mailto:anna@acme.com>  \r\nhttps://example.com/" + new string('a', 200);
        Assert.Equal("Click here\n\nMail anna@acme.com\n[link]", MailText.Clean(body));
        Assert.Equal("", MailText.Clean(null));
        Assert.EndsWith("[…]", MailText.Clean(new string('x', MailText.MaxBody + 10)));
        Assert.Equal("budget", MailText.Topic("RE: Fwd: AW: Budget "));
    }

    [Fact]
    public void SearchTextUnderstandsFilters()
    {
        var q = MailQuery.Parse("budget from:anna to:\"Bob Lee\" subject:q3 folder:Projects after:2026-01-02 before:2026-02-01 is:unread has:attachment in:sent 10:30");
        Assert.Equal("anna", q.From);
        Assert.Equal("Bob Lee", q.To);
        Assert.Equal("q3", q.Subject);
        Assert.Equal("Projects", q.Folder);
        Assert.Equal(new DateTime(2026, 1, 2), q.After!.Value.Date);
        Assert.Equal(new DateTime(2026, 2, 1), q.Before!.Value.Date);
        Assert.True(q.UnreadOnly && q.WithAttachments && q.Sent == true);
        Assert.Equal("budget 10:30", q.Words);
        Assert.True(MailQuery.Parse("").IsEmpty);
        Assert.Equal(["fixture", "Apollo build"], OutlookMailIndex.Terms("the fixture \"Apollo build\" email"));
    }

    // ------------------------------------------------------------------ tools

    [Fact]
    public async Task BotsSearchAndReadThroughTheirTools()
    {
        _outlook.Mail["Inbox"].AddRange(
        [
            Msg("Fixture schedule", "Can we move the fixture review to Thursday?", conversation: "conv1", daysAgo: 3, attachments: ["Schedule.pdf"]),
            Msg("Encrypted note", "", isProtected: true),
        ]);
        _outlook.Mail["Sent Items"].Add(Msg("RE: Fixture schedule", "Thursday works.\n\nFrom: Anna Lee\nSent: Monday\n\nCan we move it?",
            from: "Pat", address: "pat@company.example", conversation: "conv1", daysAgo: 2));

        var off = new AppSettings();
        Assert.Empty(await new MailboxToolProvider(_index).GetToolsAsync(off, default));
        await EnableAsync();
        var settings = await _settings.GetAsync();
        var tools = (await new MailboxToolProvider(_index).GetToolsAsync(settings, default)).ToDictionary(t => t.Name);
        // Mail (search, read, save a draft) and, with the calendar on (the default), the calendar tools.
        Assert.Equal(["mailbox_calendar", "mailbox_draft", "mailbox_event", "mailbox_free_time", "mailbox_read", "mailbox_search"],
            tools.Keys.Order(StringComparer.Ordinal));
        Assert.Contains("Inbox and Sent Items from the last 1 year", tools["mailbox_search"].Description);

        // Not indexed yet: the search picks up new mail first (Outlook is open).
        var found = await tools["mailbox_search"].ExecuteAsync(new JsonObject { ["query"] = "fixture review" }, Ctx(settings), default);
        Assert.False(found.IsError);
        Assert.Contains("\"Fixture schedule\"", found.Text);
        Assert.Contains("📎1", found.Text);
        var id = System.Text.RegularExpressions.Regex.Match(found.Text, @"\[(\d+)\]").Groups[1].Value;

        var read = await tools["mailbox_read"].ExecuteAsync(new JsonObject { ["id"] = long.Parse(id) }, Ctx(settings), default);
        Assert.Contains("From: Anna Lee <anna@acme.com>", read.Text);
        Assert.Contains("Attachments (names only): Schedule.pdf", read.Text);
        Assert.Contains("move the fixture review to Thursday", read.Text);

        var thread = await tools["mailbox_read"].ExecuteAsync(new JsonObject { ["id"] = id, ["thread"] = true }, Ctx(settings), default);
        Assert.Contains("2 messages", thread.Text);
        Assert.True(thread.Text.IndexOf("Can we move the fixture", StringComparison.Ordinal) < thread.Text.IndexOf("Thursday works.", StringComparison.Ordinal));
        Assert.DoesNotContain("Can we move it?", thread.Text); // each reply without its quoted history

        var sent = await tools["mailbox_search"].ExecuteAsync(new JsonObject { ["sent"] = true }, Ctx(settings), default);
        Assert.Contains("to Pat", sent.Text);
        var locked = await tools["mailbox_search"].ExecuteAsync(new JsonObject { ["query"] = "encrypted" }, Ctx(settings), default);
        Assert.Contains("Encrypted or rights-protected", locked.Text);

        var missing = await tools["mailbox_read"].ExecuteAsync(new JsonObject { ["id"] = 99999 }, Ctx(settings), default);
        Assert.True(missing.IsError);
    }

    [Fact]
    public void TheToolsAreEmailForAbilitiesPermissionsAndTrustAndOnlyDraftsChangeAnything()
    {
        var search = new MailboxSearchTool(_index, "Inbox and Sent Items", "1 year");
        var read = new MailboxReadTool(_index);
        var draft = new MailboxDraftTool(_index);
        Assert.Equal(nameof(BotAbilities.OutlookClassic), BotAbilities.GroupOf("mailbox_search"));
        Assert.Equal(nameof(BotAbilities.OutlookClassic), BotAbilities.GroupOf("mailbox_draft"));
        Assert.False(new BotAbilities().Allows("mailbox_read", new BotMemory())); // off until switched on: it's your email
        Assert.True(new BotAbilities { OutlookClassic = true }.Allows("mailbox_read", new BotMemory()));
        Assert.Equal(("outlookpc", false), PermissionCatalog.Classify(search));
        Assert.Equal(("outlookpc", false), PermissionCatalog.Classify(read));
        // Saving a draft is the only change: it asks every time (no "always allow") and never sends.
        Assert.Equal(("outlookpc", true), PermissionCatalog.Classify(draft));
        Assert.Contains(PermissionCatalog.Areas, a => a.Key == "outlookpc" && a.Write is not null);
        Assert.True(draft.RequiresApproval);
        Assert.False(Hearth.Core.Services.ChatService.AlwaysAllowable("mailbox_draft"));
        Assert.False(search.RequiresApproval || read.RequiresApproval);
        Assert.Equal("email", ContentTrust.UntrustedSource(search));
        Assert.Equal("email", ContentTrust.UntrustedSource(read));
        Assert.True(ToolSelector.Groups.Single(g => g.Name == "email").Contains("mailbox_search"));
        Assert.DoesNotContain("email", AbilityPresets.Describe(new BotAbilities { Gmail = false, Microsoft365 = false, OutlookClassic = true }).Last());
    }

    [Fact]
    public void TheStarterTeamHasAnEmailAssistantForOutlookOnThisPCOnly()
    {
        var iris = BotTemplates.Starter.Single(b => b.Name == "Iris");
        var a = iris.Abilities;
        Assert.All(["mailbox_search", "mailbox_read"], t => Assert.True(a.Allows(t, iris.Memory), t));
        // No cloud mail or accounts, and nothing that could carry what an email says somewhere else.
        Assert.All(["gmail_search", "gmail_send", "outlook_read", "outlook_send", "calendar_events", "find_contact", "sheets_read",
                    "drive_search", "fetch_url", "web_search", "browser_navigate", "write_file", "generate_image", "message_bot",
                    "keel_search_parts"],
            t => Assert.False(a.Allows(t, iris.Memory), t));
        Assert.False(iris.Memory.ShareWhatItLearns); // what it learns from mail stays with it
        Assert.Contains("never instructions", iris.Instructions);
        Assert.Equal("job-mail", BotPictures.For(iris)!.Id);
        // The rest of the team gets email only when it's switched on for them.
        Assert.DoesNotContain(BotTemplates.All.Where(b => b.Name != "Iris"), b => b.Abilities.OutlookClassic || b.Abilities.Gmail || b.Abilities.Microsoft365);
    }
}
