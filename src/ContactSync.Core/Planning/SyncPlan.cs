using ContactSync.Core.Model;

namespace ContactSync.Core.Planning;

public enum UpdateReason
{
    /// <summary>The contact changed on the master side (Outlook, or Gmail when Gmail is the master).</summary>
    ContentChanged,
    /// <summary>Unchanged in Outlook, but someone edited the Gmail copy (e.g. on the phone). Outlook wins.</summary>
    EditedInGmail,
    /// <summary>Gmail → Outlook: unchanged in Gmail, but someone edited the Outlook copy. Gmail wins.</summary>
    EditedInOutlook,
    /// <summary>An existing Gmail-only contact the user merged with this Outlook contact becomes its synced copy
    /// (keeping its photo, starred state and labels) instead of a new contact being created.</summary>
    Adopted,
}

public enum DeleteReason
{
    /// <summary>The Outlook contact was deleted or moved out of scope.</summary>
    RemovedFromOutlook,
    /// <summary>More than one Gmail contact claims the same Outlook ID (e.g. after an interrupted run); extras are removed.</summary>
    DuplicateManagedCopy,
    /// <summary>A Gmail-only contact the user merged into an Outlook contact that already has a synced copy.</summary>
    MergedIntoOutlook,
    /// <summary>Gmail → Outlook: the Gmail contact was deleted.</summary>
    RemovedFromGmail,
}

/// <summary>Gmail → Outlook: a new Outlook contact for <paramref name="Gmail"/>.</summary>
public sealed record OutlookCreateOp(TargetContact Gmail, Contact Desired, string Hash);

/// <summary>Replaces an Outlook contact's synced fields with <paramref name="Desired"/> and links it to <paramref name="Gmail"/>.</summary>
public sealed record OutlookUpdateOp(Contact Existing, TargetContact Gmail, Contact Desired, string Hash, UpdateReason Reason);

public sealed record OutlookDeleteOp(Contact Existing, DeleteReason Reason);

/// <summary>A pair that needs no content change, only its link marker set or its local link record refreshed.</summary>
public sealed record OutlookLinkOp(Contact Outlook, TargetContact Gmail, string Hash, bool SetMarker);

/// <summary>Changes to Outlook. Empty for Outlook → Gmail.</summary>
public sealed record OutlookChanges
{
    public static readonly OutlookChanges None = new();

    public IReadOnlyList<OutlookCreateOp> Creates { get; init; } = [];
    public IReadOnlyList<OutlookUpdateOp> Updates { get; init; } = [];
    public IReadOnlyList<OutlookDeleteOp> Deletes { get; init; } = [];
    /// <summary>Outlook contacts whose Gmail contact left the sync scope: the marker is cleared, nothing is deleted.</summary>
    public IReadOnlyList<Contact> Unlinks { get; init; } = [];
    public IReadOnlyList<OutlookLinkOp> Links { get; init; } = [];

    public int Count => Creates.Count + Updates.Count + Deletes.Count + Unlinks.Count;
}

public sealed record CreateOp(Contact Desired, string Hash);

public sealed record UpdateOp(TargetContact Existing, Contact Desired, string Hash, UpdateReason Reason);

public sealed record DeleteOp(TargetContact Existing, DeleteReason Reason);

/// <summary>A merge the plan carries out (adopt or remove), so the decision can be cleared once it's done.</summary>
public sealed record MergeOp(Matching.MatchKey Decision, string GmailResourceName);

public sealed record SyncPlan(
    IReadOnlyList<CreateOp> Creates,
    IReadOnlyList<UpdateOp> Updates,
    IReadOnlyList<DeleteOp> Deletes,
    int UnchangedCount,
    int ManagedCount,
    int GmailOnlyCount,
    IReadOnlyList<string> Warnings,
    string? HoldReason)
{
    /// <summary>Merge decisions this plan completes.</summary>
    public IReadOnlyList<MergeOp> Merges { get; init; } = [];

    /// <summary>Synced Gmail contacts whose Outlook contact left the sync scope: they stay in Gmail, no longer synced.</summary>
    public IReadOnlyList<TargetContact> GmailUnlinks { get; init; } = [];

    /// <summary>Changes to Outlook (Gmail → Outlook and two-way).</summary>
    public OutlookChanges Outlook { get; init; } = OutlookChanges.None;

    /// <summary>Contacts only in Outlook, left alone (Gmail → Outlook).</summary>
    public int OutlookOnlyCount { get; init; }

    public bool IsHeld => HoldReason is not null;
    public bool HasChanges => Creates.Count + Updates.Count + Deletes.Count + GmailUnlinks.Count + Outlook.Count > 0;

    /// <summary>True when the plan has link bookkeeping to save even if nothing changes.</summary>
    public bool HasLinkWork => Outlook.Links.Count > 0;

    public string Summary =>
        Outlook.Count + Outlook.Links.Count + OutlookOnlyCount > 0 && Creates.Count + Updates.Count + Deletes.Count == 0
            ? $"Outlook: create {Outlook.Creates.Count}, update {Outlook.Updates.Count}, delete {Outlook.Deletes.Count}, " +
              (Outlook.Unlinks.Count > 0 ? $"unlink {Outlook.Unlinks.Count}, " : "") +
              $"unchanged {UnchangedCount}, " + (Merges.Count > 0 ? $"merged duplicates {Merges.Count}, " : "") +
              $"Outlook-only (untouched) {OutlookOnlyCount}" + (IsHeld ? $" — HELD: {HoldReason}" : "")
            : $"create {Creates.Count}, update {Updates.Count}, delete {Deletes.Count}, unchanged {UnchangedCount}, " +
              (GmailUnlinks.Count > 0 ? $"unlink {GmailUnlinks.Count}, " : "") +
              (Merges.Count > 0 ? $"merged duplicates {Merges.Count}, " : "") +
              $"Gmail-only (untouched) {GmailOnlyCount}" + (IsHeld ? $" — HELD: {HoldReason}" : "");
}

public sealed record SafetyOptions
{
    /// <summary>Deletions at or below this count are always allowed.</summary>
    public int MinDeletesBeforeHold { get; init; } = 10;

    /// <summary>Above the minimum, hold when deletions exceed this fraction of managed contacts.</summary>
    public double MaxDeleteFraction { get; init; } = 0.10;
}
