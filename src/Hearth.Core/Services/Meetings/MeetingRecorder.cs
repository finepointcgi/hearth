using System.Text;
using Hearth.Core.Llm;
using Hearth.Core.Models;
using Hearth.Core.Services.Obsidian;

namespace Hearth.Core.Services.Meetings;

/// <summary>A recording: what it's called, when it started and which bot writes its notes.</summary>
public sealed record MeetingInfo(string Id, string Title, DateTimeOffset StartedAt, string? BotId, bool Microphone, string Sources);

/// <summary>How the last recording turned out.</summary>
public sealed record MeetingResult(string MeetingId, string Title, bool Ok, string Message, string? NotePath, string? OpenUri, DateTimeOffset At);

/// <summary>A recording kept on this computer that has no notes yet (transcription wasn't set up, the app closed…).</summary>
public sealed record PendingMeeting(string Id, string Title, DateTimeOffset StartedAt, TimeSpan Length);

/// <summary>
/// Records this computer's audio during a meeting and turns it into notes: transcribes it in pieces, has the model (the
/// bot's own, when a bot recorded it) write a summary, decisions, action items and open questions, saves the notes (and
/// the transcript) to an Obsidian vault or a folder, and posts them in the bot's chat. One recording at a time. A
/// recording that couldn't be finished is kept in Hearth's data folder until its notes are written or it's deleted.
/// </summary>
public sealed class MeetingRecorder(
    IAudioCapture capture, AudioTranscriber transcriber, SettingsStore settingsStore, BotStore bots, ConversationStore conversations,
    ILlmClientFactory llms, ModelPicker models, IAppPaths paths, ActivityLog activity, PlatformInfo platform, IBotComputer computer,
    MeetingStore store, Mail.OutlookMailIndex? outlookMail = null) : IDisposable
{
    /// <summary>How long each piece sent for transcription is (short enough for any speech server's upload limit).</summary>
    public static readonly TimeSpan ChunkLength = TimeSpan.FromMinutes(5);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SemaphoreSlim _processing = new(1, 1);
    private IAudioRecording? _recording;
    private Timer? _autoStop;

    public event Action? Changed;

    /// <summary>The recording in progress, or null.</summary>
    public MeetingInfo? Recording { get; private set; }
    /// <summary>What writing notes is doing now ("Transcribing part 2 of 6"), or null.</summary>
    public string? Working { get; private set; }
    /// <summary>How the last recording turned out (this session).</summary>
    public MeetingResult? Last { get; private set; }

    public double? Level => _recording?.Level;
    public string? CaptureError => _recording?.Error;
    public TimeSpan Elapsed => Recording is { } r ? DateTimeOffset.Now - r.StartedAt : TimeSpan.Zero;

    /// <summary>Null when this computer can record; otherwise why not.</summary>
    public string? Problem() => platform.CanUseComputer ? capture.Problem() : platform.ComputerProblem;

    private string Root => Path.Combine(paths.DataDirectory, "meetings");
    private string Folder(string id) => Path.Combine(Root, id);

    /// <summary>Starts recording. <paramref name="bot"/> writes the notes (default: the one set in Settings → Notes).</summary>
    public async Task<MeetingInfo> StartAsync(string? title, Bot? bot = null, bool? microphone = null, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (Recording is { } busy)
                throw new InvalidOperationException($"Already recording \"{busy.Title}\" (since {busy.StartedAt:h:mm tt}). Stop it first.");
            if (Problem() is { } problem) throw new InvalidOperationException(problem);
            var s = await settingsStore.GetAsync();
            bot ??= await NoteTakerAsync(s);
            var started = DateTimeOffset.Now;
            var id = started.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..4];
            var folder = Folder(id);
            Directory.CreateDirectory(folder);
            try { _recording = await capture.StartAsync(folder, microphone ?? s.Meetings.Microphone, ct); }
            catch { TryDelete(folder); throw; }
            var info = new MeetingInfo(id, CleanTitle(title, started), started, bot?.Id, _recording.Microphone, _recording.Sources);
            await Json.WriteAtomicAsync(Path.Combine(folder, "meeting.json"), info);
            Recording = info;
            var limit = TimeSpan.FromMinutes(Math.Clamp(s.Meetings.MaxMinutes, 5, 720));
            _autoStop = new Timer(_ => _ = AutoStopAsync(id, limit), null, limit, Timeout.InfiniteTimeSpan);
            await activity.AddAsync(new Activity(started, ActivityKind.Tool, $"Started recording \"{info.Title}\"", info.Sources, bot?.Id));
            Changed?.Invoke();
            return info;
        }
        finally { _gate.Release(); }
    }

    /// <summary>Stops recording and starts writing the notes in the background. Returns what was recorded.</summary>
    public async Task<(MeetingInfo info, TimeSpan length)> StopAsync(CancellationToken ct = default)
    {
        var (info, length) = await EndRecordingAsync(ct);
        _ = Task.Run(() => ProcessAsync(info.Id, CancellationToken.None));
        return (info, length);
    }

    /// <summary>Stops recording and throws the audio away.</summary>
    public async Task DiscardAsync()
    {
        var (info, _) = await EndRecordingAsync(CancellationToken.None);
        TryDelete(Folder(info.Id));
        await activity.AddAsync(new Activity(DateTimeOffset.Now, ActivityKind.Tool, $"Discarded the recording \"{info.Title}\"", null, info.BotId));
        Changed?.Invoke();
    }

    /// <summary>Renames the recording in progress (the notes take this title).</summary>
    public async Task RenameAsync(string title)
    {
        await _gate.WaitAsync();
        try
        {
            if (Recording is not { } r) return;
            Recording = r with { Title = CleanTitle(title, r.StartedAt) };
            await Json.WriteAtomicAsync(Path.Combine(Folder(r.Id), "meeting.json"), Recording);
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
    }

    private async Task<(MeetingInfo info, TimeSpan length)> EndRecordingAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            if (Recording is not { } info || _recording is not { } rec) throw new InvalidOperationException("Nothing is being recorded.");
            _autoStop?.Dispose();
            _autoStop = null;
            try { await rec.StopAsync(ct); }
            finally { _recording = null; Recording = null; Changed?.Invoke(); }
            var wav = Path.Combine(Folder(info.Id), AudioFiles.Mixed);
            var length = File.Exists(wav) && WavFile.ReadFormat(wav) is { } f ? f.Duration : DateTimeOffset.Now - info.StartedAt;
            await activity.AddAsync(new Activity(DateTimeOffset.Now, ActivityKind.Tool, $"Stopped recording \"{info.Title}\"",
                MeetingNotes.Duration(length), info.BotId));
            return (info, length);
        }
        finally { _gate.Release(); }
    }

    private async Task AutoStopAsync(string id, TimeSpan limit)
    {
        if (Recording?.Id != id) return;
        try
        {
            var (info, _) = await StopAsync();
            await activity.AddAsync(new Activity(DateTimeOffset.Now, ActivityKind.Tool, $"Recording \"{info.Title}\" stopped by itself",
                $"It reached the {MeetingNotes.Duration(limit)} limit (Settings → Notes and meetings).", info.BotId));
        }
        catch (InvalidOperationException) { /* already stopped */ }
    }

    /// <summary>Recordings kept on this computer that don't have notes yet (not the one being recorded or worked on).</summary>
    public async Task<List<PendingMeeting>> PendingAsync()
    {
        var list = new List<PendingMeeting>();
        if (!Directory.Exists(Root)) return list;
        foreach (var dir in Directory.EnumerateDirectories(Root))
        {
            var id = Path.GetFileName(dir);
            if (id == Recording?.Id || id == _workingOn) continue;
            if (await Json.ReadAsync<MeetingInfo>(Path.Combine(dir, "meeting.json")) is not { } info) continue;
            var wav = Path.Combine(dir, AudioFiles.Mixed);
            var length = File.Exists(wav) && WavFile.ReadFormat(wav) is { } f ? f.Duration : TimeSpan.Zero;
            list.Add(new PendingMeeting(info.Id, info.Title, info.StartedAt, length));
        }
        return list.OrderByDescending(p => p.StartedAt).ToList();
    }

    /// <summary>Deletes a kept recording (audio and transcript).</summary>
    public Task DeleteAsync(string id)
    {
        if (id == Recording?.Id || id == _workingOn) throw new InvalidOperationException("That recording is in use.");
        if (id.IndexOfAny(['/', '\\', '.']) >= 0) throw new ArgumentException("Not a recording.");
        TryDelete(Folder(id));
        Changed?.Invoke();
        return Task.CompletedTask;
    }

    private string? _workingOn;

    /// <summary>
    /// Writes the notes for a kept recording: transcript (kept, so a retry doesn't transcribe again), notes, saved files and
    /// the message in the bot's chat. On success the recording's folder is removed; on failure it's kept for a retry.
    /// </summary>
    public async Task<MeetingResult> ProcessAsync(string id, CancellationToken ct = default)
    {
        await _processing.WaitAsync(ct);
        _workingOn = id;
        var folder = Folder(id);
        MeetingInfo? info = null;
        Bot? bot = null;
        try
        {
            info = await Json.ReadAsync<MeetingInfo>(Path.Combine(folder, "meeting.json")) ?? throw new InvalidOperationException("That recording is gone.");
            bot = info.BotId is null ? null : await bots.GetAsync(info.BotId);
            var wav = Path.Combine(folder, AudioFiles.Mixed);
            if (!File.Exists(wav))
            {
                SetWorking("Recovering the recording");
                if (!await capture.RecoverAsync(folder, ct) || !File.Exists(wav)) throw new InvalidOperationException("The recording has no audio to work from.");
            }
            WavFile.Repair(wav);
            var length = WavFile.ReadFormat(wav)?.Duration ?? TimeSpan.Zero;
            var s = await settingsStore.GetAsync();
            // The Outlook event it was recorded in: its subject names a recording that has no title, and the invite gives
            // the notes the invitees and agenda (only for a note-taker on a local model while Outlook content must stay local).
            var invite = await OutlookEventAsync(info, bot, s);
            if (invite is not null && info.Title == CleanTitle(null, info.StartedAt))
                info = info with { Title = CleanTitle(invite.Subject, info.StartedAt) };

            var transcript = await TranscriptAsync(folder, wav, ct);

            string notes;
            if (transcript.Length == 0)
                notes = "## Summary\n- Nothing was heard in this recording. Check that the meeting plays through this computer's default " +
                        "speakers or headset, and that the microphone is on, then try again.";
            else if (await models.PickAsync(bot) is not { } model)
                notes = "## Summary\n- No model was available to write the notes, so only the transcript was saved. Pick a model, then ask for notes from the transcript.";
            else
            {
                SetWorking("Writing the notes");
                // Work with the invite stays on local models, backup servers included.
                using (Mail.OutlookPrivacy.Enter(invite is not null && s.OutlookMail.LocalModelsOnly))
                    notes = await MeetingNotes.WriteAsync(llms.CreateForBot(s, bot), model, bot, s, s.ProviderFor(bot), info.Title, info.StartedAt,
                        length, transcript, SetWorking, ct, invite is null ? null : Mail.CalendarText.Full(invite, 1500));
                if (notes.Length == 0) throw new InvalidOperationException("The model didn't write any notes. The transcript is kept; try again.");
            }

            SetWorking("Saving the notes");
            var invited = invite is null ? null
                : string.Join(", ", Mail.CalendarText.Names(invite.Required).Concat(Mail.CalendarText.Names(invite.Optional)).Distinct());
            var saved = Save(info, bot, s, length, notes, transcript, wav, invited);
            await store.SaveAsync(new SavedMeeting
            {
                Id = info.Id, Title = info.Title, FromOutlook = invite is not null, StartedAt = info.StartedAt, Seconds = Math.Round(length.TotalSeconds),
                BotId = bot?.Id, BotName = bot?.Name, Sources = info.Sources, Notes = notes, Transcript = transcript,
                Where = saved.Where, NotePath = saved.NotePath, TranscriptPath = saved.TranscriptPath, AudioPath = saved.AudioPath,
                OpenUri = saved.OpenUri,
            });

            if (bot is not null)
            {
                var conv = await conversations.GetOrCreateDirectAsync(bot);
                conv.Messages.Add(new ChatMessage
                {
                    Role = ChatRole.Assistant, BotId = bot.Id,
                    Content = $"📝 Notes from **{info.Title}** ({MeetingNotes.Duration(length)}) are saved in {saved.Where} as `{saved.Name}`.\n\n{notes}",
                });
                conv.Unread = true;
                if (invite is not null) conv.HasOutlookContent = true;
                await conversations.SaveAsync(conv);
            }
            if (invite is not null && s.Meetings.OfferFollowUp)
                try { await OfferFollowUpAsync(info, invite, notes, bot, s); }
                catch (Exception ex) when (ex is not OperationCanceledException) { /* the notes are saved; the offer is extra */ }
            await activity.AddAsync(new Activity(DateTimeOffset.Now, ActivityKind.Tool, $"Meeting notes: {info.Title}", saved.NotePath, bot?.Id));
            TryDelete(folder);
            return Last = new MeetingResult(id, info.Title, true, $"Notes saved in {saved.Where}.", saved.NotePath, saved.OpenUri, DateTimeOffset.Now);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var title = info?.Title ?? "the recording";
            var message = $"Couldn't finish the notes for \"{title}\": {ex.Message} The recording is kept; try again from the Meetings page.";
            await activity.AddAsync(new Activity(DateTimeOffset.Now, ActivityKind.Error, $"Meeting notes: {title}", ex.Message, bot?.Id, null, false));
            if (bot is not null)
            {
                var conv = await conversations.GetOrCreateDirectAsync(bot);
                conv.Messages.Add(new ChatMessage { Role = ChatRole.Assistant, BotId = bot.Id, Notice = message });
                conv.Unread = true;
                await conversations.SaveAsync(conv);
            }
            return Last = new MeetingResult(id, title, false, message, null, null, DateTimeOffset.Now);
        }
        finally
        {
            _workingOn = null;
            Working = null;
            _processing.Release();
            Changed?.Invoke();
        }
    }

    private async Task<string> TranscriptAsync(string folder, string wav, CancellationToken ct)
    {
        var path = Path.Combine(folder, "transcript.md");
        if (File.Exists(path)) return await File.ReadAllTextAsync(path, ct);
        var (ready, how) = await transcriber.StatusAsync(wavOnly: true);
        if (!ready) throw new InvalidOperationException($"Transcription isn't set up ({how}).");
        var chunks = (int)Math.Ceiling((WavFile.ReadFormat(wav)?.Duration ?? TimeSpan.Zero) / ChunkLength);
        var sb = new StringBuilder();
        var n = 0;
        foreach (var chunk in WavFile.Split(wav, ChunkLength))
        {
            SetWorking($"Transcribing part {++n} of {Math.Max(n, chunks)}");
            if (chunk.Rms < WavFile.Silence) continue;
            var text = MeetingNotes.CleanTranscriptText(await transcriber.TranscribeAsync(chunk.Wav, "part.wav", "audio/wav", ct));
            if (text.Length > 0) sb.Append($"**[{MeetingNotes.Stamp(chunk.Start)}]** {text}\n\n");
        }
        var transcript = sb.ToString().Trim();
        await File.WriteAllTextAsync(path, transcript, ct);
        return transcript;
    }

    private sealed record Saved(string NotePath, string Name, string Where, string? OpenUri, string? TranscriptPath, string? AudioPath);

    /// <summary>Writes the note, the transcript and (when kept) the audio where Settings → Notes says.</summary>
    private Saved Save(MeetingInfo info, Bot? bot, AppSettings s, TimeSpan length, string notes, string transcript, string wav,
        string? invited = null)
    {
        var (dir, vault, where) = Destination(s, bot);
        Directory.CreateDirectory(dir);
        var stem = MeetingNotes.FileStem(info.StartedAt, info.Title);
        for (var i = 2; File.Exists(Path.Combine(dir, stem + ".md")); i++) stem = $"{MeetingNotes.FileStem(info.StartedAt, info.Title)} {i}";
        var notePath = Path.Combine(dir, stem + ".md");
        var transcriptPath = Path.Combine(dir, stem + " (transcript).md");
        var audioPath = Path.Combine(dir, "Audio", stem + ".wav");

        // Obsidian links by note name; a plain folder gets relative Markdown links.
        string Link(string path, string? label = null) => vault is not null
            ? "[[" + vault.Relative(path)[..^(Path.GetExtension(path) == ".md" ? 3 : 0)] + (label is null ? "" : "|" + label) + "]]"
            : $"[{label ?? Path.GetFileName(path)}](<{Path.GetRelativePath(dir, path).Replace('\\', '/')}>)";

        string? transcriptLink = null, audioLink = null;
        if (s.Meetings.SaveTranscript)
        {
            File.WriteAllText(transcriptPath, MeetingNotes.TranscriptNote(info.Title, info.StartedAt, transcript, Link(notePath, "Meeting notes"), vault is not null),
                new UTF8Encoding(false));
            transcriptLink = Link(transcriptPath, vault is null ? "Full transcript" : null);
        }
        if (s.Meetings.KeepAudio)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(audioPath)!);
            File.Copy(wav, audioPath, overwrite: false);
            audioLink = vault is not null ? "[[" + vault.Relative(audioPath) + "]]" : Link(audioPath, "Recording");
        }
        File.WriteAllText(notePath, MeetingNotes.Compose(new MeetingNotes.NoteParts(info.Title, info.StartedAt, length, notes, bot?.Name,
            vault is not null, transcriptLink, audioLink, invited)), new UTF8Encoding(false));
        return new Saved(notePath, vault is not null ? vault.Relative(notePath) : Path.GetFileName(notePath), where,
            vault is not null ? ObsidianVault.OpenUri(notePath) : null, transcriptLink is null ? null : transcriptPath, audioLink is null ? null : audioPath);
    }

    /// <summary>The folder notes go in, the vault (when it's one) and how to say where that is.</summary>
    private (string dir, ObsidianVault? vault, string where) Destination(AppSettings s, Bot? bot)
    {
        if (s.Meetings.SaveTo == MeetingNotesDestination.Obsidian
            && (ObsidianVaults.For(bot, s) ?? ObsidianVaults.Clean(s.Obsidian.VaultPath)) is { } root && Directory.Exists(root))
        {
            var vault = new ObsidianVault(root);
            var sub = string.IsNullOrWhiteSpace(s.Meetings.VaultFolder) ? null : s.Meetings.VaultFolder;
            return (vault.FolderFor(sub), vault, $"the Obsidian vault \"{vault.Name}\"" + (sub is null ? "" : $" ({sub.Trim('/')})"));
        }
        if (s.Meetings.SaveTo == MeetingNotesDestination.Folder && ObsidianVaults.Clean(s.Meetings.FolderPath) is { } folder && Path.IsPathRooted(folder))
            return (folder, null, folder);
        var workspace = Path.Combine(computer.WorkspaceDirectory, "Meetings");
        return (workspace, null, "the workspace's Meetings folder (no vault or folder is set in Settings → Notes and meetings)");
    }

    /// <summary>The bot that writes notes when none is named: the one set in Settings → Notes, else the first with the ability.</summary>
    public async Task<Bot?> NoteTakerAsync(AppSettings? s = null)
    {
        s ??= await settingsStore.GetAsync();
        var all = await bots.ListAsync();
        return (s.Meetings.BotId is { } id ? all.FirstOrDefault(b => b.Id == id) : null) ?? all.FirstOrDefault(b => b.Abilities.MeetingNotes);
    }

    private void SetWorking(string step) { Working = step; Changed?.Invoke(); }

    /// <summary>
    /// The event in the Outlook calendar on this PC that the recording was made in: one going on when it started, or
    /// starting within 15 minutes (the nearest start wins). Null when the calendar isn't indexed, nothing fits, or the
    /// note-taker's model is a cloud one while Outlook content must stay on local models.
    /// </summary>
    private async Task<Mail.EventRecord?> OutlookEventAsync(MeetingInfo info, Bot? bot, AppSettings s)
    {
        if (outlookMail is null || !s.OutlookMail.Enabled || !s.OutlookMail.Calendar || outlookMail.Problem() is not null) return null;
        if (!Mail.OutlookPrivacy.Allows(s, s.ProviderFor(bot))) return null;
        try
        {
            var at = info.StartedAt;
            return (await outlookMail.EventsAsync(at, at.AddMinutes(15)))
                .Where(e => !e.AllDay && !e.Cancelled && e.Response != 4 && e.End > at && e.Start <= at.AddMinutes(15))
                .OrderBy(e => Math.Abs((e.Start - at).TotalMinutes)).ThenByDescending(e => e.Meeting)
                .FirstOrDefault();
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    /// <summary>
    /// Offers the follow-up email in the email assistant's chat (a bot with Outlook on this PC, Iris in the starter
    /// team): the notes and the invitees are posted there, so "draft the follow-up" is all the user has to say.
    /// Nothing is drafted or sent until they do.
    /// </summary>
    private async Task OfferFollowUpAsync(MeetingInfo info, Mail.EventRecord invite, string notes, Bot? noteTaker, AppSettings s)
    {
        var mailBot = (await bots.ListAsync())
            .Where(b => b.Abilities.OutlookClassic && b.Id != noteTaker?.Id && Mail.OutlookPrivacy.Allows(s, s.ProviderFor(b)))
            .OrderByDescending(b => b.Name == "Iris").FirstOrDefault();
        if (mailBot is null) return;
        var people = Mail.CalendarText.Names(invite.Required).Concat(Mail.CalendarText.Names(invite.Optional)).Distinct().ToList();
        var conv = await conversations.GetOrCreateDirectAsync(mailBot);
        conv.HasOutlookContent = true;
        conv.Messages.Add(new ChatMessage
        {
            Role = ChatRole.Assistant, BotId = mailBot.Id,
            Content = $"📝 {noteTaker?.Name ?? "Hearth"} wrote the notes from **{info.Title}** ({info.StartedAt:ddd MMM d, h:mm tt}). " +
                      "Want me to draft the follow-up email with the decisions and action items? Say **draft the follow-up** and " +
                      "I'll save it in your Outlook Drafts for you to review and send.\n\n" +
                      (people.Count == 0 ? "" : $"Invited: {string.Join("; ", people)}" +
                          (invite.Addresses.Length > 0 ? $" ({Short(invite.Addresses, 1200)})" : "") + "\n\n") +
                      $"---\n\n{notes}",
        });
        conv.Unread = true;
        await conversations.SaveAsync(conv);
    }

    private static string Short(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private static string CleanTitle(string? title, DateTimeOffset started) =>
        string.IsNullOrWhiteSpace(title) ? $"Meeting {started:MMM d, h:mm tt}" : title.Trim().Length > 120 ? title.Trim()[..120] : title.Trim();

    private static void TryDelete(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    /// <summary>On shutdown, a recording in progress is finished and kept, so its notes can be written next time.</summary>
    public void Dispose()
    {
        _autoStop?.Dispose();
        try { _recording?.StopAsync(CancellationToken.None).Wait(TimeSpan.FromSeconds(15)); }
        catch { /* best effort: RecoverAsync picks up what's there */ }
    }
}
