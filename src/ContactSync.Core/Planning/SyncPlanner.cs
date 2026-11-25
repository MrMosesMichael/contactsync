using ContactSync.Core.Abstractions;
using ContactSync.Core.Model;

namespace ContactSync.Core.Planning;

/// <summary>
/// Pure function from (Outlook contacts, Gmail contacts, last-known state) to a plan.
/// Invariants:
///  - Gmail-only contacts (no clientData marker) are never updated or deleted.
///  - Identity comes from the marker on the Google contact, not from local state,
///    so a lost or stale local database can't cause duplicates or wrong deletions.
///  - A plan that deletes an unusual share of managed contacts is held, not executed.
/// </summary>
public static class SyncPlanner
{
    public static SyncPlan Plan(
        IReadOnlyList<Contact> source,
        IReadOnlyList<TargetContact> target,
        IReadOnlyDictionary<string, LinkState> links,
        SafetyOptions safety,
        bool allowLargeDeletes = false)
    {
        var warnings = new List<string>();
        var creates = new List<CreateOp>();
        var updates = new List<UpdateOp>();
        var deletes = new List<DeleteOp>();
        var unchanged = 0;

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

            if (!managedBySource.TryGetValue(desired.SourceId, out var existing))
            {
                creates.Add(new CreateOp(desired, hash));
                continue;
            }

            if (!string.Equals(existing.ManagedHash, hash, StringComparison.Ordinal))
            {
                updates.Add(new UpdateOp(existing, desired, hash, UpdateReason.ContentChanged));
            }
            else if (links.TryGetValue(desired.SourceId, out var link)
                     && link.ResourceName == existing.ResourceName
                     && link.Etag is not null
                     && existing.Etag is not null
                     && link.Etag != existing.Etag)
            {
                updates.Add(new UpdateOp(existing, desired, hash, UpdateReason.EditedInGmail));
            }
            else
            {
                unchanged++;
            }
        }

        var removed = managedBySource
            .Where(kv => !seenSource.Contains(kv.Key))
            .Select(kv => new DeleteOp(kv.Value, DeleteReason.RemovedFromOutlook))
            .ToList();
        deletes.AddRange(removed);

        var managedCount = managedBySource.Count;
        var gmailOnly = target.Count(t => !t.IsManaged);

        string? hold = null;
        if (!allowLargeDeletes)
        {
            if (source.Count == 0 && managedCount > 0)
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

        return new SyncPlan(creates, updates, deletes, unchanged, managedCount, gmailOnly, warnings, hold);
    }
}
