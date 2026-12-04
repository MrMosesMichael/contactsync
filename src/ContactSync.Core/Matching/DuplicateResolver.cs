using ContactSync.Core.Abstractions;
using ContactSync.Core.Infrastructure;
using ContactSync.Core.Model;
using ContactSync.Core.Planning;
using Microsoft.Extensions.Logging;

namespace ContactSync.Core.Matching;

public sealed record ReviewChoice(DuplicateCandidate Candidate, MatchDecisionKind Kind);

public sealed record ResolveResult(int Merged, int NotDuplicates, IReadOnlyList<(DuplicateCandidate Candidate, string Error)> Failed)
{
    /// <summary>Contacts whose details were changed while saving (Outlook and Gmail together).</summary>
    public int ContactsChanged { get; init; }
}

/// <summary>
/// Saves the user's duplicate review. Keeping the master side's details needs no write: the next sync makes the
/// other side match. Keeping the other side's details, or combining both, first writes the merged details to the
/// side the next sync copies from (both sides in two-way), and only then records the decision as a plain merge.
/// So a failed write leaves the pair undecided, and nothing is lost if the app stops halfway.
/// </summary>
public static class DuplicateResolver
{
    /// <summary>The Outlook and Gmail writes a merge needs before it's recorded, and what each side ends up with.</summary>
    public sealed record MergeWrites(Contact? Outlook, Contact? Gmail);

    public static MergeWrites Plan(DuplicateCandidate c, MatchDecisionKind kind, SyncSettings sync)
    {
        var o = c.Outlook;
        var g = c.Gmail.Data;
        var result = ContactMerge.Result(kind, sync, o, g);

        // Each side keeps its own organization: Outlook its folder and categories, Gmail its labels.
        var forOutlook = result with { SourceId = o.SourceId, FolderPath = o.FolderPath, Categories = o.Categories };
        var forGmail = result with { SourceId = c.Gmail.ResourceName, FolderPath = null, Categories = g.Categories };
        var outlookChanges = MirrorToOutlookPlanner.Hash(forOutlook) != MirrorToOutlookPlanner.Hash(o);
        var gmailChanges = ContentHasher.Compute(forGmail) != ContentHasher.Compute(g with { FolderPath = null });

        return sync.Direction switch
        {
            // The next sync overwrites Gmail with Outlook, so only Outlook needs the merged details.
            SyncDirection.OutlookToGmail => new MergeWrites(outlookChanges ? forOutlook : null, null),
            SyncDirection.GmailToOutlook => new MergeWrites(null, gmailChanges ? forGmail : null),
            _ => new MergeWrites(outlookChanges ? forOutlook : null, gmailChanges ? forGmail : null),
        };
    }

    public static async Task<ResolveResult> ApplyAsync(
        IWritableContactSource? outlook,
        IContactTarget? gmail,
        ISyncStateStore state,
        IReadOnlyList<ReviewChoice> choices,
        SyncSettings sync,
        ILogger log,
        CancellationToken ct)
    {
        int merged = 0, notDuplicates = 0, changed = 0;
        var failed = new List<(DuplicateCandidate, string)>();
        foreach (var choice in choices)
        {
            ct.ThrowIfCancellationRequested();
            var c = choice.Candidate;
            try
            {
                if (choice.Kind.IsMerge())
                {
                    var writes = Plan(c, choice.Kind, sync);
                    if (writes.Outlook is { } o)
                    {
                        await (outlook ?? throw new InvalidOperationException("Outlook isn't available for writing.")).UpdateAsync(c.Outlook.SourceId, o, c.Outlook.LinkedId, ct).ConfigureAwait(false);
                        changed++;
                    }
                    if (writes.Gmail is { } g)
                    {
                        await (gmail ?? throw new InvalidOperationException("Gmail isn't available for writing.")).ReplaceDetailsAsync(c.Gmail, g, ct).ConfigureAwait(false);
                        changed++;
                    }
                    state.SaveMatchDecision(new MatchDecision(c.Gmail.ResourceName, c.Outlook.SourceId, MatchDecisionKind.Merge, DateTimeOffset.UtcNow));
                    merged++;
                }
                else
                {
                    state.SaveMatchDecision(new MatchDecision(c.Gmail.ResourceName, c.Outlook.SourceId, MatchDecisionKind.NotDuplicate, DateTimeOffset.UtcNow));
                    notDuplicates++;
                }
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or ReconnectRequiredException or NotConfiguredException))
            {
                log.LogWarning(ex, "Couldn't save a duplicate review decision");
                failed.Add((c, ex.Message));
            }
        }
        log.LogInformation("Duplicate review: {Merged} merged ({Changed} contacts updated), {NotDup} marked as different people, {Failed} failed",
            merged, changed, notDuplicates, failed.Count);
        return new ResolveResult(merged, notDuplicates, failed) { ContactsChanged = changed };
    }

    /// <summary>Saves decisions that need no writes (keeping the master side's details, or "not the same person").</summary>
    public static ResolveResult Apply(ISyncStateStore state, IReadOnlyList<ReviewChoice> choices, ILogger log, CancellationToken ct) =>
        ApplyAsync(null, null, state, choices, new SyncSettings(), log, ct).GetAwaiter().GetResult();
}
