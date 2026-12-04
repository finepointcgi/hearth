using Hearth.Core.Models;

namespace Hearth.Core.Services.Mail;

/// <summary>A mail folder in Outlook.</summary>
/// <param name="Path">How people and bots see it, e.g. "Inbox/Projects".</param>
/// <param name="Sent">The Sent Items folder (its messages are from the user).</param>
public sealed record OutlookFolder(string Path, string StoreId, string EntryId, bool Sent = false);

/// <summary>One row of a folder listing: enough to tell what's new, changed or gone without opening the message.</summary>
public sealed record OutlookListing(string EntryId, DateTime ReceivedUtc, DateTime ModifiedUtc, bool? Unread = null);

/// <summary>One message, as read from Outlook.</summary>
public sealed class OutlookMessage
{
    public string EntryId { get; init; } = "";
    public DateTime ReceivedUtc { get; init; }
    public DateTime ModifiedUtc { get; init; }
    public string FromName { get; init; } = "";
    public string FromAddress { get; init; } = "";
    /// <summary>The To line as Outlook shows it (display names).</summary>
    public string To { get; init; } = "";
    public string Cc { get; init; } = "";
    /// <summary>Recipients' email addresses, space-separated (the To and Cc lines are names).</summary>
    public string RecipientAddresses { get; init; } = "";
    public string Subject { get; init; } = "";
    /// <summary>Plain text, cleaned up. Empty for encrypted or rights-protected messages.</summary>
    public string Body { get; init; } = "";
    /// <summary>Encrypted (S/MIME) or rights-protected: the body isn't read.</summary>
    public bool Protected { get; init; }
    public IReadOnlyList<string> Attachments { get; init; } = [];
    public string ConversationId { get; init; } = "";
    public bool Unread { get; init; }
    /// <summary>0 low, 1 normal, 2 high.</summary>
    public int Importance { get; init; } = 1;
    public string Categories { get; init; } = "";
    /// <summary>Sensitivity label names (Microsoft Purview), when the message has them.</summary>
    public string Labels { get; init; } = "";
}

/// <summary>
/// One calendar entry as read from Outlook: an appointment, a meeting, or one occurrence of a recurring one (which
/// share the series' entry id, so an occurrence is known by its entry id and start).
/// </summary>
public sealed class OutlookEvent
{
    public string EntryId { get; init; } = "";
    public DateTime StartUtc { get; init; }
    public DateTime EndUtc { get; init; }
    public DateTime ModifiedUtc { get; init; }
    /// <summary>Unchanged since Hearth last read it: only the times above were read.</summary>
    public bool Unchanged { get; init; }
    public bool AllDay { get; init; }
    public string Subject { get; init; } = "";
    public string Location { get; init; } = "";
    public string Organizer { get; init; } = "";
    /// <summary>Required and optional attendees as Outlook shows them (display names, "; "-separated).</summary>
    public string Required { get; init; } = "";
    public string Optional { get; init; } = "";
    /// <summary>Attendees' email addresses, space-separated.</summary>
    public string Addresses { get; init; } = "";
    /// <summary>The notes, without join links and passcodes (<see cref="MailText.Agenda"/>).</summary>
    public string Body { get; init; } = "";
    public string Categories { get; init; } = "";
    /// <summary>Outlook's "Show as": 0 free, 1 tentative, 2 busy, 3 out of office, 4 working elsewhere.</summary>
    public int Busy { get; init; } = 2;
    /// <summary>The user's answer: 0 none, 1 organizer, 2 tentative, 3 accepted, 4 declined, 5 not answered.</summary>
    public int Response { get; init; }
    public bool Recurring { get; init; }
    /// <summary>Has attendees (not just a personal appointment).</summary>
    public bool Meeting { get; init; }
    public bool Cancelled { get; init; }
    public bool Private { get; init; }
    public bool Online { get; init; }

    /// <summary>What tells one occurrence from another.</summary>
    public string Key => KeyOf(EntryId, StartUtc);
    public static string KeyOf(string entryId, DateTime startUtc) => $"{entryId}|{startUtc.Ticks}";
}

/// <summary>Outlook, while a piece of work runs on its thread. Everything here is read-only.</summary>
public interface IOutlookSession
{
    /// <summary>
    /// The default calendar's events overlapping <paramref name="fromUtc"/>–<paramref name="toUtc"/>, recurring ones as
    /// separate occurrences, by start, at most <paramref name="max"/>. Events in <paramref name="known"/> (by
    /// <see cref="OutlookEvent.Key"/>, with their modified time) that haven't changed come back <see cref="OutlookEvent.Unchanged"/>.
    /// </summary>
    IReadOnlyList<OutlookEvent> Events(DateTime fromUtc, DateTime toUtc, IReadOnlyDictionary<string, DateTime> known, int max);
    /// <summary>The default mailbox's mail folders in <paramref name="scope"/>.</summary>
    IReadOnlyList<OutlookFolder> Folders(OutlookMailScope scope);
    /// <summary>Messages received since <paramref name="sinceUtc"/>, newest first, at most <paramref name="max"/>.</summary>
    IReadOnlyList<OutlookListing> List(OutlookFolder folder, DateTime sinceUtc, int max);
    /// <summary>Opens one message; null when it's gone or isn't an email.</summary>
    OutlookMessage? Read(OutlookFolder folder, string entryId);
    /// <summary>
    /// Saves an email in Outlook's Drafts folder for the user to review and send. Never sends. Throws
    /// <see cref="OutlookDraftException"/> with a message for the person when it can't.
    /// </summary>
    OutlookSavedDraft SaveDraft(OutlookDraft draft) => throw new OutlookDraftException("Saving drafts isn't available here.");
}

/// <summary>A draft to save in Outlook: a reply (to an indexed email) or a new email.</summary>
public sealed record OutlookDraft(string Body, string? Subject = null, string? To = null, string? Cc = null,
    string? ReplyToEntryId = null, string? ReplyToStoreId = null, bool ReplyAll = false);

/// <summary>What was saved in Drafts.</summary>
public sealed record OutlookSavedDraft(string Subject, string To, string Cc);

/// <summary>A draft couldn't be saved; the message is for the person.</summary>
public sealed class OutlookDraftException(string message) : Exception(message);

/// <summary>
/// Outlook (classic) on this computer, through its object model. Hearth reads mail only while Outlook is open, so it
/// never starts Outlook (or a profile prompt) on its own.
/// </summary>
public interface IOutlookClassic
{
    /// <summary>Why Outlook (classic) can't be used here; null when it can.</summary>
    string? Problem();
    /// <summary>Outlook is open.</summary>
    bool IsRunning { get; }
    /// <summary>Runs <paramref name="work"/> against the open Outlook on a thread of its own (its object model needs one).</summary>
    Task<T> RunAsync<T>(Func<IOutlookSession, T> work, CancellationToken ct);
}

/// <summary>Hosts without Outlook (phones, Linux, macOS, Docker).</summary>
public sealed class NoOutlookClassic : IOutlookClassic
{
    public string? Problem() => "Outlook (classic) email works in the Windows desktop app.";
    public bool IsRunning => false;
    public Task<T> RunAsync<T>(Func<IOutlookSession, T> work, CancellationToken ct) =>
        Task.FromException<T>(new OutlookUnavailableException(Problem()!));
}

/// <summary>Outlook can't be reached (not open, not installed, or it refused); the message is for the person.</summary>
public sealed class OutlookUnavailableException(string message, bool denied = false) : Exception(message)
{
    /// <summary>Outlook (or the organization's policy) refused access: don't keep retrying in the background.</summary>
    public bool Denied { get; } = denied;
}
