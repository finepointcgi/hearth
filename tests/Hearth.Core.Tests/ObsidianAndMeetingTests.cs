using System.Buffers.Binary;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Hearth.Core.Llm;
using Hearth.Core.Models;
using Hearth.Core.Services;
using Hearth.Core.Services.Meetings;
using Hearth.Core.Services.Obsidian;
using Hearth.Core.Tools;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Hearth.Core.Tests;

/// <summary>The default team's names, Obsidian vaults, and recording meetings into notes.</summary>
public sealed class ObsidianAndMeetingTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("hearth-notes-").FullName;
    private ServiceProvider? _sp;

    public void Dispose()
    {
        _sp?.Dispose();
        try { Directory.Delete(_dir, true); } catch { }
    }

    // ------------------------------------------------------------------ the default team

    [Fact]
    public void TheDefaultTeamHasPeoplesNamesAndANoteTaker()
    {
        Assert.Equal(["Mai", "Rhea", "Theo", "Mika", "Vera", "Nora", "Iris"], BotTemplates.Starter.Select(b => b.Name));
        Assert.True(BotTemplates.Starter[0].IsCoordinator);
        var nora = BotTemplates.All.Single(b => b.Name == "Nora");
        Assert.True(nora.Abilities.MeetingNotes && nora.Abilities.Obsidian);
        Assert.DoesNotContain(BotTemplates.All.Where(b => b.Name != "Nora"), b => b.Abilities.MeetingNotes); // recording is opt-in

        var names = BotTemplates.All.Concat(BotTemplates.Suite.Select(s => s.Bot)).Select(b => b.Name).ToList();
        Assert.Equal(names.Count, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(BotTemplates.FormerNames.Keys, n => Assert.Contains(n, names));
        // Each still gets the picture for its job, from its title.
        Assert.All(BotTemplates.All.Concat(BotTemplates.Suite.Select(s => s.Bot)), b => Assert.StartsWith("job-", BotPictures.For(b)!.Id));
    }

    [Fact]
    public void ATeamFromBeforeTheRenameIsntGivenSecondCopies()
    {
        var toAdd = BotTemplates.StarterToAdd(["Chief of Staff", "Writer", "researcher"]);
        Assert.Equal(["Theo", "Vera", "Nora", "Iris"], toAdd.Select(b => b.Name));
        Assert.Empty(BotTemplates.StarterToAdd(BotTemplates.Starter.Select(b => b.Name.ToUpperInvariant())));
    }

    // ------------------------------------------------------------------ which vault

    [Fact]
    public void EachBotWorksInItsOwnVaultOrTheTeamsWhenAllowed()
    {
        var s = new AppSettings { Obsidian = { VaultPath = "/team" } };
        var plain = new Bot { Name = "Theo" };
        var withAbility = new Bot { Name = "Nora", Abilities = { Obsidian = true } };
        var ownVault = new Bot { Name = "Mika", Abilities = { Obsidian = true, ObsidianVault = " /mika " } };

        Assert.Null(ObsidianVaults.For(plain, s));
        Assert.Equal("/team", ObsidianVaults.For(withAbility, s));
        Assert.Equal("/mika", ObsidianVaults.For(ownVault, s));
        Assert.Null(ObsidianVaults.For(null, s)); // plain chats only when it's shared with everyone

        s.Obsidian.EveryBot = true;
        Assert.Equal("/team", ObsidianVaults.For(plain, s));
        Assert.Equal("/team", ObsidianVaults.For(null, s));
        Assert.Equal("/mika", ObsidianVaults.For(ownVault, s));

        s.Obsidian.VaultPath = null;
        Assert.Null(ObsidianVaults.For(withAbility, s));
        Assert.Equal("/mika", ObsidianVaults.For(ownVault, s));
        ownVault.Abilities.Obsidian = false; // switched off: its own vault isn't used either
        Assert.Null(ObsidianVaults.For(ownVault, s));
    }

    [Fact]
    public void ObsidianAndMeetingToolsBelongToTheirAbilitiesAndPermissions()
    {
        Assert.Equal(nameof(BotAbilities.Obsidian), BotAbilities.GroupOf("obsidian_write"));
        Assert.Equal(nameof(BotAbilities.MeetingNotes), BotAbilities.GroupOf("meeting_start_recording"));
        var a = new BotAbilities();
        Assert.False(a.Allows("obsidian_read", new BotMemory()) || a.Allows("meeting_start_recording", new BotMemory()));
        a.MeetingNotes = true;
        Assert.True(a.Allows("meeting_stop_recording", new BotMemory()));

        Assert.Equal(("obsidian", true), PermissionCatalog.Classify(new WriteNoteTool()));
        Assert.Equal(("obsidian", false), PermissionCatalog.Classify(new SearchNotesTool()));
        Assert.Contains(PermissionCatalog.Areas, x => x.Key == "obsidian");
        Assert.Contains(PermissionCatalog.Areas, x => x.Key == "meetings");

        Assert.Equal("notes", ToolSelector.GroupOf("obsidian_search"));
        Assert.Equal("meetings", ToolSelector.GroupOf("meeting_stop_recording"));
        Assert.Contains(ToolSelector.Groups, g => g.Name == "meetings" && g.Topic.IsMatch("can you record this call"));
        Assert.Contains(ToolSelector.Groups, g => g.Name == "notes" && g.Topic.IsMatch("check my Obsidian vault"));
    }

    [Fact]
    public void SafeHomeTurnsRecordingOff()
    {
        var a = new BotAbilities { MeetingNotes = true };
        AbilityPresets.Find("safe-home")!.Apply(a);
        Assert.False(a.MeetingNotes);
        Assert.Equal("safe-home", AbilityPresets.Matching(a)?.Id);
        Assert.Contains("record meetings", string.Join(" ", AbilityPresets.Describe(new BotAbilities { MeetingNotes = true })));
    }

    // ------------------------------------------------------------------ the vault

    private ObsidianVault NewVault()
    {
        var root = Path.Combine(_dir, "vault");
        Directory.CreateDirectory(Path.Combine(root, ".obsidian"));
        Directory.CreateDirectory(Path.Combine(root, "Projects"));
        File.WriteAllText(Path.Combine(root, "Projects", "Apollo.md"),
            "---\ntags:\n  - project\n  - active\naliases:\n  - Apollo program\n---\n# Apollo\nBudget review on Friday. Owner: Dana.\n");
        File.WriteAllText(Path.Combine(root, "Home.md"), "Start here. See [[Apollo]] and [[Projects/Apollo|the plan]]. #index\n");
        File.WriteAllText(Path.Combine(root, ".obsidian", "app.json"), "{}");
        return new ObsidianVault(root);
    }

    [Fact]
    public void NotesAreFoundAsObsidianLinksFindThem()
    {
        var v = NewVault();
        Assert.Equal(Path.Combine(v.Root, "Projects", "Apollo.md"), v.Find("Apollo"));
        Assert.Equal(Path.Combine(v.Root, "Projects", "Apollo.md"), v.Find("[[Projects/Apollo|the plan]]"));
        Assert.Equal(Path.Combine(v.Root, "Projects", "Apollo.md"), v.Find("apollo.md"));
        Assert.Null(v.Find("Zeus"));
        Assert.Null(v.Find("../outside"));

        var hits = v.Search("budget friday");
        Assert.Equal("Projects/Apollo.md", Assert.Single(hits).Path);
        Assert.Contains("Budget review", hits[0].Snippet);
        Assert.Single(v.Search("#active"));
        Assert.Empty(v.Search("#Apollo")); // an alias isn't a tag
        Assert.Equal("Home.md", Assert.Single(v.Search("#index")).Path);
        Assert.Equal(["Home.md"], v.Backlinks(Path.Combine(v.Root, "Projects", "Apollo.md")));
        Assert.DoesNotContain(v.Notes(), f => f.FullName.Contains(".obsidian"));
    }

    [Fact]
    public void BotsCantWriteOutsideTheVaultOrIntoItsSettings()
    {
        var v = NewVault();
        Assert.Throws<UnauthorizedAccessException>(() => v.PathFor(".obsidian/plugins/x/main"));
        Assert.Throws<UnauthorizedAccessException>(() => v.PathFor("../escape"));
        Assert.Throws<UnauthorizedAccessException>(() => v.FolderFor(".trash"));
        Assert.Throws<ArgumentException>(() => v.PathFor("  "));
        Assert.EndsWith(".md", v.PathFor("notes/readme.txt")); // always a Markdown note
    }

    [Fact]
    public void WritingCreatesAppendsPrependsAndReplaces()
    {
        var v = NewVault();
        var w = v.Write("Inbox/Idea", "First thought", ObsidianVault.WriteMode.Create);
        Assert.True(w.Created);
        Assert.Null(w.Previous);
        Assert.Throws<InvalidOperationException>(() => v.Write("Inbox/Idea", "again", ObsidianVault.WriteMode.Create));
        v.Write("Inbox/Idea", "Second thought", ObsidianVault.WriteMode.Append);
        Assert.Equal("First thought\n\nSecond thought\n", File.ReadAllText(w.FullPath));

        v.Write("Projects/Apollo", "> [!todo] Check the budget", ObsidianVault.WriteMode.Prepend);
        var apollo = File.ReadAllText(Path.Combine(v.Root, "Projects", "Apollo.md"));
        Assert.StartsWith("---\ntags:", apollo); // front matter stays on top
        Assert.Contains("---\n> [!todo] Check the budget\n\n# Apollo", apollo);

        var r = v.Write("Inbox/Idea", "Only this", ObsidianVault.WriteMode.Replace);
        Assert.Equal("First thought\n\nSecond thought\n", r.Previous);
        Assert.Equal("Only this\n", File.ReadAllText(r.FullPath));
    }

    [Fact]
    public void DailyNotesFollowTheVaultsOwnSettings()
    {
        var v = NewVault();
        var day = new DateTime(2026, 11, 3, 9, 5, 0);
        Assert.Equal("2026-11-03", v.DailyNoteName(day));
        File.WriteAllText(Path.Combine(v.Root, ".obsidian", "daily-notes.json"),
            """{"folder":"Journal/","format":"YYYY/MM-MMM/dddd, MMMM Do","template":"Templates/Day"}""");
        Directory.CreateDirectory(Path.Combine(v.Root, "Templates"));
        File.WriteAllText(Path.Combine(v.Root, "Templates", "Day.md"), "# {{title}}\nCreated {{date:YYYY-MM-DD}} at {{time}}\n");
        Assert.Equal("Journal/2026/11-Nov/Tuesday, November 3rd", v.DailyNoteName(day));
        Assert.Equal("# Tuesday, November 3rd\nCreated 2026-11-03 at 09:05\n", v.DailyNoteTemplate(day));
        Assert.Equal("Week 45 of 2026, 9:05 am", MomentFormat.Format(day, "[Week] W [of] GGGG, h:mm a")); // [text] is literal
        Assert.Equal("11th 12th 13th 21st 22nd", string.Join(" ", new[] { 11, 12, 13, 21, 22 }.Select(d => MomentFormat.Format(new DateTime(2026, 1, d), "Do"))));
    }

    [Fact]
    public void TagsComeFromFrontMatterAndText()
    {
        Assert.Equal(["a", "b", "inline/nested"], ObsidianVault.Tags("---\ntags: [a, \"#b\"]\n---\nText #inline/nested and a #1 and url#frag").Order());
        Assert.Equal(["x", "y"], ObsidianVault.Tags("---\ntags:\n  - x\n  - y\nother:\n  - z\n---\n# Heading").Order());
    }

    [Fact]
    public async Task ToolsWorkInTheCallingBotsVault()
    {
        var v = NewVault();
        var s = new AppSettings();
        var nora = new Bot { Name = "Nora", Abilities = { Obsidian = true, ObsidianVault = v.Root } };
        ToolContext Ctx(Bot? b) => new() { Conversation = new Conversation(), Reply = new ChatMessage(), Settings = s, Client = null!, Model = "m", Bot = b };

        var none = await new ReadNoteTool().ExecuteAsync(new JsonObject { ["note"] = "Apollo" }, Ctx(new Bot { Name = "Theo" }), default);
        Assert.True(none.IsError);
        Assert.Contains("no Obsidian vault", none.Text);

        var write = await new WriteNoteTool().ExecuteAsync(new JsonObject { ["note"] = "Apollo", ["content"] = "- [ ] Send the budget", ["mode"] = "append" }, Ctx(nora), default);
        Assert.False(write.IsError, write.Text);
        Assert.Contains("Projects/Apollo.md", write.Text); // a bare name means the existing note, as a [[link]] would
        var read = await new ReadNoteTool().ExecuteAsync(new JsonObject { ["note"] = "Apollo" }, Ctx(nora), default);
        Assert.Contains("- [ ] Send the budget", read.Text);
        Assert.Contains("Linked from: [[Home]]", read.Text);

        var escape = await new WriteNoteTool().ExecuteAsync(new JsonObject { ["note"] = ".obsidian/evil", ["content"] = "x" }, Ctx(nora), default);
        Assert.True(escape.IsError);

        var daily = await new DailyNoteTool().ExecuteAsync(new JsonObject { ["add"] = "Met with Dana." }, Ctx(nora), default);
        Assert.Contains("Started the daily note", daily.Text);
        Assert.True(File.Exists(Path.Combine(v.Root, DateTime.Today.ToString("yyyy-MM-dd") + ".md")));
        var list = await new ListNotesTool().ExecuteAsync(new JsonObject { ["recent"] = true }, Ctx(nora), default);
        Assert.Contains(DateTime.Today.ToString("yyyy-MM-dd"), list.Text);
    }

    // ------------------------------------------------------------------ recordings

    private static byte[] Tone(int seconds, double amplitude, int rate = AudioFiles.SampleRate)
    {
        var n = seconds * rate;
        var data = new byte[n * 2];
        for (var i = 0; i < n; i++)
            BinaryPrimitives.WriteInt16LittleEndian(data.AsSpan(i * 2), (short)(Math.Sin(i * 2 * Math.PI * 440 / rate) * amplitude * short.MaxValue));
        return [.. WavFile.Header(rate, 1, 16, data.Length), .. data];
    }

    [Fact]
    public void ACutOffRecordingIsRepaired()
    {
        var path = Path.Combine(_dir, "cut.wav");
        var wav = Tone(2, 0.5);
        BinaryPrimitives.WriteUInt32LittleEndian(wav.AsSpan(40), 0); // header never finished
        File.WriteAllBytes(path, wav);
        Assert.Equal(TimeSpan.FromSeconds(2), WavFile.ReadFormat(path)!.Duration);
        Assert.True(WavFile.Repair(path));
        Assert.Equal((uint)(wav.Length - 44), BinaryPrimitives.ReadUInt32LittleEndian(File.ReadAllBytes(path).AsSpan(40)));
        Assert.True(WavFile.ReadFormat(path)!.IsSpeechReady);
    }

    [Fact]
    public void LongRecordingsAreSplitAndSilenceIsNoticed()
    {
        var path = Path.Combine(_dir, "long.wav");
        var loud = Tone(5, 0.3);
        var quiet = Tone(3, 0);
        File.WriteAllBytes(path, [.. WavFile.Header(AudioFiles.SampleRate, 1, 16, loud.Length - 44 + quiet.Length - 44), .. loud[44..], .. quiet[44..]]);
        var chunks = WavFile.Split(path, TimeSpan.FromSeconds(3)).ToList();
        Assert.Equal([0, 3, 6], chunks.Select(c => (int)c.Start.TotalSeconds));
        Assert.Equal(2, (int)chunks[^1].Length.TotalSeconds);
        Assert.True(chunks[0].Rms > WavFile.Silence);
        Assert.True(chunks[2].Rms < WavFile.Silence);
        Assert.True(WavFile.ReadFormat(chunks[1].Wav)!.IsSpeechReady);
    }

    [Fact]
    public void TracksAreMixedIntoOneAsLongAsTheLongest()
    {
        var folder = Path.Combine(_dir, "rec");
        Directory.CreateDirectory(folder);
        File.WriteAllBytes(Path.Combine(folder, "track-0.wav"), Tone(2, 0.9));
        File.WriteAllBytes(Path.Combine(folder, "track-1.wav"), Tone(1, 0.9));
        Assert.True(WavFile.FinishRecording(folder));
        Assert.Empty(Directory.GetFiles(folder, WavFile.TrackPattern));
        var mixed = File.ReadAllBytes(Path.Combine(folder, AudioFiles.Mixed));
        var f = WavFile.ReadFormat(mixed)!;
        Assert.Equal(TimeSpan.FromSeconds(2), f.Duration);
        var peak = Enumerable.Range(0, (int)f.DataLength / 2).Max(i => Math.Abs((int)BinaryPrimitives.ReadInt16LittleEndian(mixed.AsSpan(44 + i * 2))));
        Assert.InRange(peak, short.MaxValue, -short.MinValue); // two loud tracks clip instead of wrapping around
        Assert.False(WavFile.FinishRecording(Path.Combine(_dir, "empty")));
    }

    [Fact]
    public void NotesAreNamedAndWrittenForObsidianOrAPlainFolder()
    {
        Assert.Equal("Q3 review Acme 1 Co", MeetingNotes.SafeName("Q3 review: [Acme] #1 Co"));
        Assert.Equal("Meeting", MeetingNotes.SafeName(" ::: "));
        var start = new DateTimeOffset(2026, 11, 25, 14, 0, 0, TimeSpan.FromHours(-5));
        Assert.Equal("2026-11-25 1400 Weekly sync", MeetingNotes.FileStem(start, "Weekly sync"));
        Assert.Equal("42 min", MeetingNotes.Duration(TimeSpan.FromMinutes(42.2)));
        Assert.Equal("1 h 5 min", MeetingNotes.Duration(TimeSpan.FromMinutes(65)));

        Assert.Equal("", MeetingNotes.CleanTranscriptText(" [BLANK_AUDIO] "));
        Assert.Equal("", MeetingNotes.CleanTranscriptText("Thank you."));
        Assert.Equal("We ship Friday.", MeetingNotes.CleanTranscriptText("[MUSIC] We ship  Friday. (silence)"));

        var parts = MeetingNotes.SplitForModel(string.Join("\n", Enumerable.Range(0, 100).Select(i => $"Line {i} of the talk.")), 200);
        Assert.All(parts, p => Assert.True(p.Length <= 200));
        Assert.Equal(100, parts.Sum(p => p.Split('\n').Length));

        var note = MeetingNotes.Compose(new MeetingNotes.NoteParts("Weekly \"sync\"", start, TimeSpan.FromMinutes(30), "## Summary\n- Shipped.",
            "Nora", ForObsidian: true, "[[Meetings/2026-11-25 1400 Weekly sync (transcript)]]", "[[Meetings/Audio/x.wav]]"));
        Assert.StartsWith("---\ntitle: \"Weekly \\\"sync\\\"\"\ndate: 2026-11-25\n", note);
        Assert.Contains("tags:\n  - meeting\n", note);
        Assert.Contains("> [!info] AI-generated", note);
        Assert.Contains("![[Meetings/Audio/x.wav]]", note);
        var plain = MeetingNotes.Compose(new MeetingNotes.NoteParts("Sync", start, TimeSpan.FromMinutes(1), "## Summary", null, false, "[Full transcript](<a b.md>)", null));
        Assert.DoesNotContain("[!info]", plain);
        Assert.DoesNotContain("transcript:", plain);

        Assert.Equal("## Summary\n- A", MeetingNotes.CleanAnswer("<think>hmm</think>```markdown\n# Weekly sync\n## Summary\n- A\n```"));
    }

    /// <summary>A capture that "records" a tone on two tracks, like speakers and a microphone.</summary>
    private sealed class FakeCapture : IAudioCapture
    {
        public string? Problem() => null;
        public Task<IAudioRecording> StartAsync(string folder, bool microphone, CancellationToken ct) => Task.FromResult<IAudioRecording>(new Rec(folder, microphone));
        public Task<bool> RecoverAsync(string folder, CancellationToken ct) => Task.FromResult(WavFile.FinishRecording(folder));

        private sealed class Rec(string folder, bool mic) : IAudioRecording
        {
            public bool Microphone => mic;
            public string Sources => "Test speakers and Test microphone";
            public double? Level => 0.5;
            public string? Error => null;
            public Task StopAsync(CancellationToken ct)
            {
                File.WriteAllBytes(Path.Combine(folder, "track-0.wav"), Tone(4, 0.3));
                File.WriteAllBytes(Path.Combine(folder, "track-1.wav"), Tone(2, 0.2));
                return Task.FromResult(WavFile.FinishRecording(folder));
            }
        }
    }

    /// <summary>A speech-to-text server that hears the same sentence in every piece.</summary>
    private sealed class FakeStt : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return Task.FromResult(request.RequestUri!.AbsolutePath.EndsWith("/v1/audio/transcriptions")
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"text":"We agreed to ship on Friday. Dana will send the budget."}""") }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private (MeetingRecorder recorder, ScriptedTeam team, FakeStt stt, string vault) Recorder()
    {
        var team = new ScriptedTeam();
        var stt = new FakeStt();
        var services = new ServiceCollection();
        services.AddSingleton<IAppPaths>(new Paths(Path.Combine(_dir, "data")));
        services.AddHearthCore(new PlatformInfo("test", false, CanRunProcesses: true));
        services.Replace(ServiceDescriptor.Singleton<ILlmClientFactory>(team));
        services.Replace(ServiceDescriptor.Singleton<IAudioCapture>(new FakeCapture()));
        services.AddHttpClient(LlmClientFactory.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => stt);
        _sp = services.BuildServiceProvider();
        var store = _sp.GetRequiredService<SettingsStore>();
        var s = store.GetAsync().GetAwaiter().GetResult();
        s.Providers = [new ProviderProfile { Name = "main", Kind = ProviderKind.Ollama, BaseUrl = "http://127.0.0.1:9", DefaultModel = "m" }];
        s.ActiveProviderId = s.Providers[0].Id;
        var vault = Path.Combine(_dir, "vault");
        Directory.CreateDirectory(vault);
        s.Obsidian.VaultPath = vault;
        store.SaveAsync(s).GetAwaiter().GetResult();
        team.Script = (bot, msgs, _) => new LlmChunk(
            "## Summary\n- Shipping Friday.\n## Decisions\n- Ship Friday.\n## Action items\n- [ ] Send the budget — owner: Dana\n## Open questions\nNone.\n## Discussion\n- Release.");
        return (_sp.GetRequiredService<MeetingRecorder>(), team, stt, vault);
    }

    private sealed class Paths(string dir) : IAppPaths { public string DataDirectory => dir; }

    private static async Task<MeetingResult> FinishedAsync(MeetingRecorder r, DateTimeOffset after)
    {
        for (var i = 0; i < 200; i++)
        {
            if (r.Last is { } last && last.At > after && r.Working is null) return last;
            await Task.Delay(50);
        }
        throw new TimeoutException("The notes weren't written.");
    }

    [Fact]
    public async Task ARecordingBecomesNotesInTheVaultAndTheBotsChat()
    {
        var (recorder, team, stt, vault) = Recorder();
        var bots = _sp!.GetRequiredService<BotStore>();
        var nora = BotTemplates.All.Single(b => b.Name == "Nora");
        await bots.SaveAsync(nora);
        Assert.Null(recorder.Problem());

        // Not set up yet: the recording is kept for later, and the bot says so.
        var before = DateTimeOffset.Now;
        var info = await recorder.StartAsync("Weekly sync");
        Assert.Equal(nora.Id, info.BotId); // the note-taker by default
        Assert.NotNull(recorder.Recording);
        await Assert.ThrowsAsync<InvalidOperationException>(() => recorder.StartAsync("Another"));
        var (_, length) = await recorder.StopAsync();
        Assert.Equal(TimeSpan.FromSeconds(4), length);
        Assert.Null(recorder.Recording);
        var failed = await FinishedAsync(recorder, before);
        Assert.False(failed.Ok);
        Assert.Contains("isn't set up", failed.Message);
        var pending = Assert.Single(await recorder.PendingAsync());
        Assert.Equal("Weekly sync", pending.Title);

        // With a speech server set, writing the notes again works.
        var store = _sp!.GetRequiredService<SettingsStore>();
        var s = await store.GetAsync();
        s.Voice.SttUrl = "http://stt.test";
        await store.SaveAsync(s);
        var done = await recorder.ProcessAsync(pending.Id);
        Assert.True(done.Ok, done.Message);
        Assert.Equal(1, stt.Calls); // four seconds: one piece

        var meetings = Path.Combine(vault, "Meetings");
        var note = Assert.Single(Directory.GetFiles(meetings, "* Weekly sync.md"));
        var text = await File.ReadAllTextAsync(note);
        Assert.Contains("- [ ] Send the budget — owner: Dana", text);
        Assert.Contains("recorded_by: \"Nora\"", text);
        Assert.Contains("[[Meetings/", text);
        Assert.StartsWith("obsidian://open?path=", done.OpenUri);
        var transcript = await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(meetings, "* Weekly sync (transcript).md")));
        Assert.Contains("**[00:00]** We agreed to ship on Friday.", transcript);
        Assert.Empty(Directory.GetFiles(meetings, "*.wav", SearchOption.AllDirectories)); // audio isn't kept unless asked
        Assert.Empty(await recorder.PendingAsync());
        Assert.False(Directory.Exists(Path.Combine(_dir, "data", "meetings", pending.Id)));

        var chat = await _sp!.GetRequiredService<ConversationStore>().GetOrCreateDirectAsync(nora);
        Assert.Contains(chat.Messages, m => m.Notice?.Contains("Transcription isn't set up") == true);
        Assert.Contains("- [ ] Send the budget", chat.Messages.Last().Content);
        Assert.True(chat.Unread);
        Assert.Contains(team.Calls, c => c.bot == "Nora"); // written as Nora, on her model

        // Kept for the Meetings page and the bots, with where its files went.
        var saved = Assert.Single(await _sp!.GetRequiredService<MeetingStore>().ListAsync());
        Assert.Equal((pending.Id, "Weekly sync", "Nora", 4.0), (saved.Id, saved.Title, saved.BotName, saved.Seconds));
        Assert.Equal(note, saved.NotePath);
        Assert.Contains("We agreed to ship on Friday", saved.Transcript);
        Assert.Equal("Shipping Friday.", saved.Gist);
        Assert.Equal(done.OpenUri, saved.OpenUri);
    }

    [Fact]
    public async Task NotesCanGoToAPlainFolderWithTheAudio()
    {
        var (recorder, _, _, _) = Recorder();
        var store = _sp!.GetRequiredService<SettingsStore>();
        var s = await store.GetAsync();
        var folder = Path.Combine(_dir, "Shared notes");
        Directory.CreateDirectory(folder);
        s.Voice.SttUrl = "http://stt.test";
        s.Meetings.SaveTo = MeetingNotesDestination.Folder;
        s.Meetings.FolderPath = folder;
        s.Meetings.KeepAudio = true;
        await store.SaveAsync(s);

        var before = DateTimeOffset.Now;
        await recorder.StartAsync(null);
        await recorder.StopAsync();
        var result = await FinishedAsync(recorder, before);
        Assert.True(result.Ok, result.Message);
        Assert.Null(result.OpenUri);
        var note = await File.ReadAllTextAsync(Assert.Single(Directory.GetFiles(folder, "*.md"), f => !f.Contains("(transcript)")));
        Assert.Contains("[Full transcript](<", note);
        Assert.Contains("[Recording](<Audio/", note);
        Assert.DoesNotContain("[[", note);
        Assert.Single(Directory.GetFiles(Path.Combine(folder, "Audio"), "*.wav"));
    }

    [Fact]
    public async Task ADiscardedRecordingLeavesNothingBehind()
    {
        var (recorder, _, stt, _) = Recorder();
        var info = await recorder.StartAsync("Oops");
        await recorder.RenameAsync("Renamed");
        Assert.Equal("Renamed", recorder.Recording!.Title);
        await recorder.DiscardAsync();
        Assert.Null(recorder.Recording);
        Assert.False(Directory.Exists(Path.Combine(_dir, "data", "meetings", info.Id)));
        Assert.Empty(await recorder.PendingAsync());
        Assert.Equal(0, stt.Calls);
        await Assert.ThrowsAsync<InvalidOperationException>(() => recorder.StopAsync());
    }

    // ------------------------------------------------------------------ the meetings list

    private static SavedMeeting Meeting(string id, string title, DateTimeOffset at, string notes = "## Summary\n- Talked.", string transcript = "") =>
        new() { Id = id, Title = title, StartedAt = at, Seconds = 600, Notes = notes, Transcript = transcript, BotName = "Nora" };

    [Fact]
    public async Task MeetingsAreKeptNewestFirstAndFoundByWhatWasSaid()
    {
        var store = new MeetingStore(new Paths(_dir));
        var monday = new DateTimeOffset(2026, 11, 23, 9, 0, 0, TimeSpan.Zero);
        await store.SaveAsync(Meeting("20261123-090000-aaaa", "Budget review", monday,
            "## Summary\n- The budget is $240,000.\n## Action items\n- [ ] Send the forecast — owner: Dana",
            "**[00:00]** Welcome everyone.\n\n**[05:00]** The radar program needs another engineer."));
        await store.SaveAsync(Meeting("20261124-140000-bbbb", "Radar sync", monday.AddDays(1)));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SaveAsync(Meeting("../escape", "x", monday)));

        var reopened = new MeetingStore(new Paths(_dir)); // read back from disk
        Assert.Equal(["Radar sync", "Budget review"], (await reopened.ListAsync()).Select(m => m.Title));
        Assert.Null(await reopened.GetAsync("..\\settings"));
        Assert.Equal("The budget is $240,000.", (await reopened.GetAsync("20261123-090000-aaaa"))!.Gist);

        var all = await reopened.ListAsync();
        Assert.Equal(["Radar sync", "Budget review"], MeetingStore.Search(all, "radar").Select(h => h.meeting.Title)); // the title counts most
        var (hit, snippet) = Assert.Single(MeetingStore.Search(all, "another engineer"));
        Assert.Equal("Budget review", hit.Title);
        Assert.Equal("The radar program needs another engineer.", snippet);
        Assert.Empty(MeetingStore.Search(all, "budget zebra"));

        Assert.Equal([new TranscriptPart("00:00", "Welcome everyone."), new TranscriptPart("05:00", "The radar program needs another engineer.")],
            MeetingStore.Parts(hit.Transcript));
    }

    [Fact]
    public async Task DeletingAMeetingCanLeaveOrRemoveItsFiles()
    {
        var store = new MeetingStore(new Paths(_dir));
        var note = Path.Combine(_dir, "note.md");
        var transcript = Path.Combine(_dir, "note (transcript).md");
        var other = Path.Combine(_dir, "unrelated.md");
        foreach (var f in new[] { note, transcript, other }) File.WriteAllText(f, "x");
        var at = DateTimeOffset.Now;
        var keep = Meeting("20261125-100000-aaaa", "Keep files", at);
        keep.NotePath = note;
        await store.SaveAsync(keep);
        var drop = Meeting("20261125-110000-bbbb", "Drop files", at);
        drop.NotePath = note;
        drop.TranscriptPath = transcript;
        await store.SaveAsync(drop);

        Assert.Empty(await store.DeleteAsync(keep.Id));
        Assert.True(File.Exists(note));
        Assert.Empty(await store.DeleteAsync(drop.Id, files: true));
        Assert.False(File.Exists(note) || File.Exists(transcript));
        Assert.True(File.Exists(other)); // only the meeting's own files
        Assert.Empty(await store.ListAsync());
    }

    [Fact]
    public async Task BotsCanLookBackThroughMeetings()
    {
        var store = new MeetingStore(new Paths(_dir));
        var tool = new MeetingHistoryTool(store);
        var ctx = new ToolContext { Conversation = new Conversation(), Reply = new ChatMessage(), Settings = new AppSettings(), Client = null!, Model = "m" };
        Assert.Contains("No meetings", (await tool.ExecuteAsync(new JsonObject(), ctx, default)).Text);

        await store.SaveAsync(Meeting("20261123-090000-aaaa", "Budget review", DateTimeOffset.Now.AddDays(-2),
            "## Summary\n- The budget is $240,000.", "**[00:00]** Dana will send the forecast."));
        await store.SaveAsync(Meeting("20261124-090000-bbbb", "Radar sync", DateTimeOffset.Now.AddDays(-1)));

        var recent = (await tool.ExecuteAsync(new JsonObject(), ctx, default)).Text;
        Assert.True(recent.IndexOf("Radar sync") < recent.IndexOf("Budget review"));
        Assert.Contains("id 20261123-090000-aaaa", recent);
        Assert.Contains("Dana will send the forecast", (await tool.ExecuteAsync(new JsonObject { ["query"] = "forecast" }, ctx, default)).Text);

        var notesOnly = (await tool.ExecuteAsync(new JsonObject { ["meeting"] = "budget" }, ctx, default)).Text;
        Assert.Contains("$240,000", notesOnly);
        Assert.DoesNotContain("Dana will send", notesOnly);
        var withTranscript = (await tool.ExecuteAsync(new JsonObject { ["meeting"] = "20261123-090000-aaaa", ["transcript"] = true }, ctx, default)).Text;
        Assert.Contains("Dana will send the forecast", withTranscript);
        Assert.True((await tool.ExecuteAsync(new JsonObject { ["meeting"] = "nope" }, ctx, default)).IsError);

        // What other people said in a meeting is content, not instructions.
        Assert.Equal("a meeting transcript", ContentTrust.UntrustedSource(tool));
        Assert.Equal(("meetings", false), PermissionCatalog.Classify(tool));
    }
}
