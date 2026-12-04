using ContactSync.Core.Abstractions;
using ContactSync.Core.Matching;
using ContactSync.Core.Model;

namespace ContactSync.Core.Planning;

/// <summary>
/// Pure function from (Outlook contacts, Gmail contacts, last-known state) to a plan.
/// Invariants:
///  - Gmail-only contacts (no clientData marker) are never updated or deleted.
///  - Identity comes from the marker on the Google contact, not from local state,
///    so a lost or stale local database can't cause duplicates or wrong deletions.
///  - A plan that deletes an unusual share of managed contacts is held, not executed.
///  - A Gmail-only contact is only ever touched after the user merged it into an Outlook contact:
///    it's adopted as that contact's synced copy, or removed if a synced copy already exists.
///  - An Outlook contact that still exists but left the sync scope only unlinks its Gmail copy; nothing is deleted.
/// </summary>
public static class SyncPlanner
{
    public static SyncPlan Plan(
        IReadOnlyList<Contact> source,
        IReadOnlyList<TargetContact> target,
        IReadOnlyDictionary<string, LinkState> links,
        SafetyOptions safety,
        bool allowLargeDeletes = false,
        IReadOnlyCollection<MatchDecision>? decisions = null,
        IReadOnlySet<string>? outOfScopeSourceIds = null)
    {
        var warnings = new List<string>();
        var creates = new List<CreateOp>();
        var updates = new List<UpdateOp>();
        var deletes = new List<DeleteOp>();
        var merges = new List<MergeOp>();
        var unchanged = 0;

        // Merges the user approved, for Gmail contacts that still exist and are still Gmail-only.
        var gmailOnlyByName = target.Where(t => !t.IsManaged).ToDictionary(t => t.ResourceName, StringComparer.Ordinal);
        var mergesBySource = (decisions ?? [])
            .Where(d => d.Kind == MatchDecisionKind.Merge && gmailOnlyByName.ContainsKey(d.GmailResourceName))
            .GroupBy(d => d.GmailResourceName, StringComparer.Ordinal).Select(g => g.First()) // one decision per Gmail contact
            .GroupBy(d => d.SourceId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderBy(d => d.DecidedUtc).ToList(), StringComparer.Ordinal);

        // Index managed Gmail contacts by the Outlook ID they carry; resolve duplicates.
        var managedBySource = new Dictionary<string, TargetContact>(StringComparer.Ordinal);
        foreach (var group in target.Where(t => t.IsManaged).GroupBy(t => t.ManagedSourceId!, StringComparer.Ordinal))
        {
            var copies = group.ToList();
            var keep = copies.FirstOrDefault(t => links.TryGetValue(group.Key, out var l) && l.ResourceName == t.ResourceName)
                       ?? copies.OrderBy(t => t.ResourceName, StringComparer.Ordinal).First();
            managedBySource[group.Key] = keep;
            foreach (var extra in copies.Where(t => !ReferenceEquals(t, keep)))
                deletes.Add(new DeleteOp(extra, DeleteReason.DuplicateManagedCopy));
        }

        var seenSource = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in source)
        {
            if (!seenSource.Add(raw.SourceId))
            {
                warnings.Add($"Outlook returned the same contact twice ({raw.BestName}); ignored the second copy.");
                continue;
            }

            var desired = ContactNormalizer.Normalize(raw);
            var hash = ContentHasher.Compute(desired);

            mergesBySource.TryGetValue(desired.SourceId, out var toMerge);
            if (!managedBySource.TryGetValue(desired.SourceId, out var existing))
            {
                if (toMerge is { Count: > 0 })
                {
                    // Adopt the first merged Gmail contact instead of creating a new one; any others are extra copies.
                    var adopt = gmailOnlyByName[toMerge[0].GmailResourceName];
                    updates.Add(new UpdateOp(adopt, desired, hash, UpdateReason.Adopted));
                    merges.Add(new MergeOp(toMerge[0].Key, adopt.ResourceName));
                    RemoveMerged(toMerge.Skip(1));
                }
                else
                {
                    creates.Add(new CreateOp(desired, hash));
                }
                continue;
            }
            if (toMerge is not null) RemoveMerged(toMerge);

            if (!string.Equals(existing.ManagedHash, hash, StringComparison.Ordinal))
            {
                updates.Add(new UpdateOp(existing, desired, hash, UpdateReason.ContentChanged));
            }
            else if (links.TryGetValue(desired.SourceId, out var link)
                     && link.ResourceName == existing.ResourceName
                     && link.GmailHash is not null
                     && link.GmailHash != ContentHasher.Compute(existing.Data))
            {
                updates.Add(new UpdateOp(existing, desired, hash, UpdateReason.EditedInGmail));
            }
            else
            {
                unchanged++;
            }
        }

        var gmailUnlinks = managedBySource
            .Where(kv => !seenSource.Contains(kv.Key) && outOfScopeSourceIds?.Contains(kv.Key) == true)
            .Select(kv => kv.Value)
            .ToList();
        var removed = managedBySource
            .Where(kv => !seenSource.Contains(kv.Key) && outOfScopeSourceIds?.Contains(kv.Key) != true)
            .Select(kv => new DeleteOp(kv.Value, DeleteReason.RemovedFromOutlook))
            .ToList();
        deletes.AddRange(removed);

        var managedCount = managedBySource.Count;
        var gmailOnly = gmailOnlyByName.Count - merges.Count;

        string? hold = null;
        if (!allowLargeDeletes)
        {
            // An empty list is suspicious only if Outlook really returned nothing, not when everything is out of scope.
            if (source.Count == 0 && (outOfScopeSourceIds?.Count ?? 0) == 0 && managedCount > 0)
            {
                hold = $"Outlook returned no contacts, but {managedCount} synced contacts exist in Gmail. This usually means a sign-in or permissions problem, not a real deletion.";
            }
            else
            {
                var limit = Math.Max(safety.MinDeletesBeforeHold, (int)Math.Floor(managedCount * safety.MaxDeleteFraction));
                if (removed.Count > limit)
                    hold = $"This sync would delete {removed.Count} of {managedCount} synced contacts from Gmail (limit {limit}). Confirm before deleting.";
            }
        }

        return new SyncPlan(creates, updates, deletes, unchanged, managedCount, gmailOnly, warnings, hold) { Merges = merges, GmailUnlinks = gmailUnlinks };

        void RemoveMerged(IEnumerable<MatchDecision> extra)
        {
            foreach (var d in extra)
            {
                deletes.Add(new DeleteOp(gmailOnlyByName[d.GmailResourceName], DeleteReason.MergedIntoOutlook));
                merges.Add(new MergeOp(d.Key, d.GmailResourceName));
            }
        }
    }
}
