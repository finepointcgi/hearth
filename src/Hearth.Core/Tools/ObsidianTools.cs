using System.Text;
using System.Text.Json.Nodes;
using Hearth.Core.Models;
using Hearth.Core.Services;
using Hearth.Core.Services.Obsidian;

namespace Hearth.Core.Tools;

/// <summary>
/// Obsidian: bots search, read and write notes in a vault on this computer. Offered when there's a team vault (Settings →
/// Notes) or a bot has a vault of its own; each call works in the vault of the bot making it.
/// </summary>
public sealed class ObsidianToolProvider(BotStore bots, PlatformInfo platform) : IToolProvider
{
    public async Task<IReadOnlyList<ITool>> GetToolsAsync(AppSettings settings, CancellationToken ct)
    {
        if (!platform.AccountMayUseComputer) return [];
        var any = ObsidianVaults.Clean(settings.Obsidian.VaultPath) is not null
            || (await bots.ListAsync()).Any(b => b.Abilities.Obsidian && ObsidianVaults.Clean(b.Abilities.ObsidianVault) is not null);
        return any ? [new SearchNotesTool(), new ReadNoteTool(), new ListNotesTool(), new WriteNoteTool(), new DailyNoteTool()] : [];
    }
}

/// <summary>What the Obsidian tools share: finding the caller's vault and saying so when there's none.</summary>
public abstract class ObsidianTool : ITool, IPermissionInfo
{
    public abstract string Name { get; }
    public abstract string DisplayName { get; }
    public abstract string Icon { get; }
    public abstract string Description { get; }
    public abstract JsonObject Parameters { get; }
    public virtual bool RequiresApproval => false;
    public string Area => "obsidian";
    public string AreaTitle => "Obsidian";
    public abstract bool IsWrite { get; }

    public async Task<ToolResult> ExecuteAsync(JsonObject args, ToolContext ctx, CancellationToken ct)
    {
        if (ObsidianVaults.For(ctx.Bot, ctx.Settings) is not { } root)
            return ToolResult.Error($"{(ctx.Bot is null ? "This chat has" : ctx.Bot.Name + " has")} no Obsidian vault. " +
                "Set the team vault in Settings → Notes, or give this bot its own vault under Abilities → Obsidian.");
        if (!Directory.Exists(root)) return ToolResult.Error($"The Obsidian vault folder {root} can't be found. Check it in Settings → Notes.");
        try { return await RunAsync(new ObsidianVault(root), args, ctx, ct); }
        catch (Exception ex) when (ex is ArgumentException or UnauthorizedAccessException or InvalidOperationException or IOException)
        {
            return ToolResult.Error(ex.Message);
        }
    }

    protected abstract Task<ToolResult> RunAsync(ObsidianVault vault, JsonObject args, ToolContext ctx, CancellationToken ct);

    /// <summary>Offers a change for undo (put back the earlier text, or delete a new note).</summary>
    protected static void OfferUndo(ObsidianVault.WriteResult w)
    {
        UndoScope.Offer(new UndoStep("file", w.Previous is null ? $"Delete the note {w.RelativePath}" : $"Put back the earlier {w.RelativePath}",
            new JsonObject { ["path"] = w.FullPath, ["previous"] = w.Previous, ["after"] = UndoLog.Hash(File.ReadAllBytes(w.FullPath)) }));
    }

    protected const int MaxReadChars = 40_000;
}

public sealed class SearchNotesTool : ObsidianTool
{
    public override string Name => "obsidian_search";
    public override string DisplayName => "Search notes";
    public override string Icon => "🔎";
    public override string Description =>
        "Search the user's Obsidian vault (their Markdown notes). Every word must appear in the note's name or text; " +
        "words starting with # must be tags on the note. Returns note paths with the matching lines.";
    public override JsonObject Parameters => Schema.Object(
        ("query", "string", "Words to find, e.g. \"budget Q3\" or \"#project apollo\"", true),
        ("folder", "string", "Only search this folder of the vault", false),
        ("limit", "integer", "Most results to return (default 15)", false));
    public override bool IsWrite => false;

    protected override Task<ToolResult> RunAsync(ObsidianVault vault, JsonObject args, ToolContext ctx, CancellationToken ct)
    {
        var query = args.Str("query")?.Trim() ?? "";
        if (query.Length == 0) return Task.FromResult(ToolResult.Error("Give some words to search for."));
        var found = vault.Search(query, args.Str("folder"), (int)(args.Num("limit") ?? 15));
        if (found.Count == 0) return Task.FromResult(new ToolResult($"No notes in \"{vault.Name}\" match \"{query}\"."));
        var sb = new StringBuilder($"{found.Count} note(s) in \"{vault.Name}\":\n");
        foreach (var m in found) sb.AppendLine($"- {m.Path}: {m.Snippet}");
        return Task.FromResult(new ToolResult(sb.ToString()));
    }
}

public sealed class ReadNoteTool : ObsidianTool
{
    public override string Name => "obsidian_read";
    public override string DisplayName => "Read note";
    public override string Icon => "📓";
    public override string Description =>
        "Read a note from the user's Obsidian vault, by its path or just its name as in a [[wikilink]]. Also lists the notes that link to it.";
    public override JsonObject Parameters => Schema.Object(("note", "string", "The note's path or name, e.g. \"Projects/Apollo\" or \"Apollo\"", true));
    public override bool IsWrite => false;

    protected override async Task<ToolResult> RunAsync(ObsidianVault vault, JsonObject args, ToolContext ctx, CancellationToken ct)
    {
        var name = args.Str("note") ?? "";
        if (vault.Find(name) is not { } path) return ToolResult.Error($"No note named \"{ObsidianVault.CleanName(name)}\" in \"{vault.Name}\". Try obsidian_search.");
        if (new FileInfo(path).Length > ObsidianVault.MaxNoteBytes) return ToolResult.Error("That note is larger than 2 MB.");
        var text = await File.ReadAllTextAsync(path, ct);
        var links = vault.Backlinks(path);
        var sb = new StringBuilder($"# {vault.Relative(path)}\n\n{Schema.Truncate(text, MaxReadChars)}");
        if (links.Count > 0) sb.Append("\n\nLinked from: ").Append(string.Join(", ", links.Select(l => $"[[{l[..^3]}]]")));
        return new ToolResult(sb.ToString());
    }
}

public sealed class ListNotesTool : ObsidianTool
{
    public override string Name => "obsidian_list";
    public override string DisplayName => "List notes";
    public override string Icon => "🗂️";
    public override string Description =>
        "List what's in the user's Obsidian vault: the folders and notes in one folder, or the most recently changed notes.";
    public override JsonObject Parameters => Schema.Object(
        ("folder", "string", "Folder inside the vault (default: the top)", false),
        ("recent", "boolean", "List the most recently changed notes in the whole vault instead", false));
    public override bool IsWrite => false;

    protected override Task<ToolResult> RunAsync(ObsidianVault vault, JsonObject args, ToolContext ctx, CancellationToken ct)
    {
        var sb = new StringBuilder();
        if (args.Bool("recent"))
        {
            sb.AppendLine($"Recently changed notes in \"{vault.Name}\":");
            foreach (var f in vault.Notes().OrderByDescending(f => f.LastWriteTime).Take(30))
                sb.AppendLine($"- {vault.Relative(f.FullName)} ({f.LastWriteTime:MMM d, h:mm tt})");
            return Task.FromResult(new ToolResult(sb.ToString()));
        }
        var dir = vault.FolderFor(args.Str("folder"));
        if (!Directory.Exists(dir)) return Task.FromResult(ToolResult.Error("No such folder in the vault."));
        sb.AppendLine($"{(dir == vault.Root ? vault.Name : vault.Relative(dir))}/");
        foreach (var d in Directory.EnumerateDirectories(dir).Where(d => !Path.GetFileName(d).StartsWith('.')).Order().Take(200))
            sb.AppendLine($"  📁 {Path.GetFileName(d)}/");
        var notes = Directory.EnumerateFiles(dir, "*.md").Order().ToList();
        foreach (var f in notes.Take(300)) sb.AppendLine($"  📄 {Path.GetFileNameWithoutExtension(f)}");
        if (notes.Count > 300) sb.AppendLine($"  … and {notes.Count - 300} more");
        return Task.FromResult(new ToolResult(sb.ToString()));
    }
}

public sealed class WriteNoteTool : ObsidianTool
{
    public override string Name => "obsidian_write";
    public override string DisplayName => "Write note";
    public override string Icon => "✏️";
    public override string Description =>
        "Create a note in the user's Obsidian vault, or add to or replace one. Write Obsidian Markdown: [[wikilinks]] to " +
        "other notes, #tags, \"- [ ]\" tasks and optional YAML front matter. Mode create (default) refuses to overwrite; " +
        "append adds to the end; prepend adds to the top (after the front matter); replace rewrites the whole note. " +
        "Every change can be undone.";
    public override JsonObject Parameters
    {
        get
        {
            var p = Schema.Object(
                ("note", "string", "Path inside the vault, e.g. \"Projects/Apollo kickoff\" (.md is added)", true),
                ("content", "string", "Markdown to write", true),
                ("mode", "string", "create, append, prepend or replace", false));
            p["properties"]!["mode"]!["enum"] = new JsonArray("create", "append", "prepend", "replace");
            return p;
        }
    }
    public override bool IsWrite => true;

    protected override Task<ToolResult> RunAsync(ObsidianVault vault, JsonObject args, ToolContext ctx, CancellationToken ct)
    {
        var content = args.Str("content") ?? "";
        if (content.Trim().Length == 0) return Task.FromResult(ToolResult.Error("There's nothing to write."));
        var mode = (args.Str("mode") ?? "create").Trim().ToLowerInvariant() switch
        {
            "append" => ObsidianVault.WriteMode.Append,
            "prepend" => ObsidianVault.WriteMode.Prepend,
            "replace" or "overwrite" => ObsidianVault.WriteMode.Replace,
            _ => ObsidianVault.WriteMode.Create,
        };
        // A bare name that matches an existing note elsewhere in the vault means that note (as a [[link]] would).
        var name = args.Str("note") ?? "";
        if (mode != ObsidianVault.WriteMode.Create && !ObsidianVault.CleanName(name).Contains('/') && vault.Find(name) is { } existing)
            name = vault.Relative(existing);
        var w = vault.Write(name, content, mode);
        OfferUndo(w);
        var verb = w.Created ? "Created" : mode switch { ObsidianVault.WriteMode.Append => "Added to", ObsidianVault.WriteMode.Prepend => "Added to the top of", _ => "Rewrote" };
        return Task.FromResult(new ToolResult($"{verb} {w.RelativePath} in \"{vault.Name}\" ({content.Length:N0} chars). Link to it as [[{w.RelativePath[..^3]}]]."));
    }
}

public sealed class DailyNoteTool : ObsidianTool
{
    public override string Name => "obsidian_daily_note";
    public override string DisplayName => "Daily note";
    public override string Icon => "📅";
    public override string Description =>
        "Read today's (or another day's) daily note in the user's Obsidian vault, or add to it. Uses the vault's own " +
        "Daily notes folder, date format and template.";
    public override JsonObject Parameters => Schema.Object(
        ("add", "string", "Markdown to add to the end of the daily note (leave out to just read it)", false),
        ("date", "string", "Which day, YYYY-MM-DD (default today)", false));
    public override bool IsWrite => true;

    protected override async Task<ToolResult> RunAsync(ObsidianVault vault, JsonObject args, ToolContext ctx, CancellationToken ct)
    {
        var date = DateTime.Today;
        if (args.Str("date") is { Length: > 0 } d && !DateTime.TryParse(d, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out date))
            return ToolResult.Error("Give the date as YYYY-MM-DD.");
        var name = vault.DailyNoteName(date);
        var path = vault.PathFor(name);
        if (args.Str("add") is not { } add || add.Trim().Length == 0)
            return File.Exists(path)
                ? new ToolResult($"# {vault.Relative(path)}\n\n{Schema.Truncate(await File.ReadAllTextAsync(path, ct), MaxReadChars)}")
                : new ToolResult($"There's no daily note for {date:MMMM d, yyyy} yet ({name}.md).");
        ObsidianVault.WriteResult w;
        if (File.Exists(path)) w = vault.Write(name, add, ObsidianVault.WriteMode.Append);
        else
        {
            var start = vault.DailyNoteTemplate(date);
            w = vault.Write(name, start.Trim().Length == 0 ? add : start.TrimEnd() + "\n\n" + add.Trim(), ObsidianVault.WriteMode.Create);
        }
        OfferUndo(w);
        return new ToolResult($"{(w.Created ? "Started" : "Added to")} the daily note {w.RelativePath}.");
    }
}
