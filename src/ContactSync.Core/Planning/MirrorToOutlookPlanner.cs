using ContactSync.Core.Abstractions;
using ContactSync.Core.Infrastructure;
using ContactSync.Core.Matching;
using ContactSync.Core.Model;

namespace ContactSync.Core.Planning;

/// <summary>
/// Gmail → Outlook: Gmail is the master copy and Outlook mirrors the Gmail contacts in scope. The rules mirror
/// <see cref="SyncPlanner"/>'s:
///  - Outlook contacts ContactSync didn't create or link are never changed or deleted.
///  - Identity comes from markers on the contacts (see <see cref="Pairing"/>), not from local state.
///  - An edit made to a synced Outlook contact is put back from Gmail.
///  - A Gmail contact that leaves the scope (its label removed) only unlinks its Outlook copy; nothing is deleted.
///  - A plan that deletes an unusual share of synced contacts is held.
/// Outlook can hold less than Gmail (<see cref="OutlookShape"/>), so all comparisons are in Outlook's shape.
/// </summary>
public static class MirrorToOutlookPlanner
{
    /// <summary>Fingerprint of a contact as Outlook would hold it, ignoring the folder (an Outlook-only concept).</summary>
    public static string Hash(Contact c) => ContentHasher.Compute(OutlookShape.Project(c) with { FolderPath = null });

    /// <summary>What the Outlook copy of <paramref name="gmail"/> should contain.</summary>
    public static Contact Desired(TargetContact gmail, string? scopeLabel) =>
        OutlookShape.Project(gmail.Data with
        {
            FolderPath = null,
            Categories = GmailLabels.ToOutlookCategories(gmail.Data.Categories, scopeLabel),
        });

    public static SyncPlan Plan(
        IReadOnlyList<Contact> outlook,
        IReadOnlyList<TargetContact> gmail,
        IReadOnlyDictionary<string, LinkState> links,
        GmailScope scope,
        SafetyOptions safety,
        bool allowLargeDeletes = false,
        IReadOnlyCollection<MatchDecision>? decisions = null)
    {
        var warnings = new List<string>();
        var creates = new List<OutlookCreateOp>();
        var updates = new List<OutlookUpdateOp>();
        var deletes = new List<OutlookDeleteOp>();
        var unlinks = new List<Contact>();
        var linkOps = new List<OutlookLinkOp>();
        var merges = new List<MergeOp>();
        var unchanged = 0;
        var scopeLabel = scope.FilterLabel;

        var pairing = Pairing.Build(outlook, gmail, links);
        foreach (var extra in pairing.ExtraOutlook) deletes.Add(new OutlookDeleteOp(extra, DeleteReason.DuplicateManagedCopy));
        var removed = pairing.DanglingOutlook.Select(o => new OutlookDeleteOp(o, DeleteReason.RemovedFromGmail)).ToList();
        deletes.AddRange(removed);

        foreach (var (o, g) in pairing.Pairs)
        {
            if (!scope.Includes(g.Data))
            {
                // Left the scope. Clear our marker if the Outlook contact carries one; never delete.
                if (o.LinkedId is not null) unlinks.Add(o);
                continue;
            }
            var desired = Desired(g, scopeLabel);
            var wanted = Hash(desired);
            var actual = Hash(o);
            links.TryGetValue(o.SourceId, out var link);
            var known = link is not null && link.ResourceName == g.ResourceName;

            if (wanted == actual)
            {
                unchanged++;
                if (o.LinkedId != g.ResourceName || !known || link!.ContentHash != wanted || link.OutlookHash != actual)
                    linkOps.Add(new OutlookLinkOp(o, g, wanted, SetMarker: o.LinkedId != g.ResourceName));
            }
            else if (known && link!.ContentHash == wanted && link.OutlookHash is not null && link.OutlookHash != actual)
            {
                updates.Add(new OutlookUpdateOp(o, g, desired, wanted, UpdateReason.EditedInOutlook));
            }
            else if (known && link!.ContentHash == wanted && link.OutlookHash == actual)
            {
                // Outlook stores this contact slightly differently from what was sent (and nothing changed since).
                unchanged++;
            }
            else
            {
                updates.Add(new OutlookUpdateOp(o, g, desired, wanted, UpdateReason.ContentChanged));
            }
        }

        // Gmail contacts in scope with no Outlook copy yet: adopt an Outlook contact the user merged with it, or create one.
        var outlookOnly = pairing.UnpairedOutlook.ToDictionary(o => o.SourceId, StringComparer.Ordinal);
        var mergeFor = (decisions ?? [])
            .Where(d => d.Kind == MatchDecisionKind.Merge)
            .GroupBy(d => d.GmailResourceName, StringComparer.Ordinal)
            .ToDictionary(grp => grp.Key, grp => grp.OrderBy(d => d.DecidedUtc).First(), StringComparer.Ordinal);
        var adopted = new HashSet<string>(StringComparer.Ordinal);
        foreach (var g in pairing.UnpairedGmail.Where(g => scope.Includes(g.Data)))
        {
            var desired = Desired(g, scopeLabel);
            if (mergeFor.TryGetValue(g.ResourceName, out var d) && outlookOnly.TryGetValue(d.SourceId, out var target) && adopted.Add(target.SourceId))
            {
                updates.Add(new OutlookUpdateOp(target, g, desired, Hash(desired), UpdateReason.Adopted));
                merges.Add(new MergeOp(d.Key, g.ResourceName));
            }
            else
            {
                creates.Add(new OutlookCreateOp(g, desired, Hash(desired)));
            }
        }

        var synced = pairing.Pairs.Count + pairing.DanglingOutlook.Count;
        string? hold = null;
        if (!allowLargeDeletes)
        {
            if (gmail.Count == 0 && synced > 0)
            {
                hold = $"Gmail returned no contacts, but {synced} synced contacts exist in Outlook. This usually means a sign-in or permissions problem, not a real deletion.";
            }
            else
            {
                var limit = Math.Max(safety.MinDeletesBeforeHold, (int)Math.Floor(synced * safety.MaxDeleteFraction));
                if (removed.Count > limit)
                    hold = $"This sync would delete {removed.Count} of {synced} synced contacts from Outlook (limit {limit}). Confirm before deleting.";
            }
        }

        return new SyncPlan([], [], [], unchanged, synced, pairing.UnpairedGmail.Count(g => !scope.Includes(g.Data)), warnings, hold)
        {
            Merges = merges,
            Outlook = new OutlookChanges { Creates = creates, Updates = updates, Deletes = deletes, Unlinks = unlinks, Links = linkOps },
            OutlookOnlyCount = outlookOnly.Count - adopted.Count,
        };
    }
}
