using ContactSync.Core.Model;

namespace ContactSync.Core.Planning;

public enum UpdateReason
{
    /// <summary>The contact changed in Outlook.</summary>
    ContentChanged,
    /// <summary>Unchanged in Outlook, but someone edited the Gmail copy (e.g. on the phone). Outlook wins.</summary>
    EditedInGmail,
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

    public bool IsHeld => HoldReason is not null;
    public bool HasChanges => Creates.Count + Updates.Count + Deletes.Count > 0;

    public string Summary =>
        $"create {Creates.Count}, update {Updates.Count}, delete {Deletes.Count}, unchanged {UnchangedCount}, " +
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
