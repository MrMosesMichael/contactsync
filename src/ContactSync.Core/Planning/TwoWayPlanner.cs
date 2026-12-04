using System.Text.Json;
using ContactSync.Core.Abstractions;
using ContactSync.Core.Infrastructure;
using ContactSync.Core.Matching;
using ContactSync.Core.Model;

namespace ContactSync.Core.Planning;

/// <summary>
/// Two-way sync. Each synced pair is compared with the contact both sides agreed on after the last sync (the base,
/// stored with the link):
///  - A side whose contact is unchanged since then contributes nothing; changes on the other side are copied over.
///  - When both sides changed, the contact is merged detail by detail: emails, phones, addresses, websites and
///    labels/categories item by item (an addition on either side is kept; a removal wins over an untouched item),
///    and a single detail changed differently on both sides is decided by the conflict rule.
///  - Outlook can hold less than Gmail (<see cref="OutlookShape"/>), so Outlook's side is always compared in Outlook's
///    shape: details Outlook has no room for stay in Gmail and are never read as deleted in Outlook.
///  - A contact deleted on one side is deleted on the other, unless it was edited there since the last sync (then
///    it's kept and unlinked, and the next run copies it back). Large deletions are held, as in one-way sync.
///  - A pair that leaves both scopes is unlinked on both sides; nothing is deleted.
///  - New contacts that look like someone on the other side wait for the duplicate review instead of being copied.
/// Labels: Gmail labels and Outlook categories sync both ways, except ContactSync's own label, Gmail's built-in
/// groups and labels Gmail has for Outlook folders (those stay Outlook → Gmail only). The Gmail scope label syncs
/// like any other, so a contact labelled "Sync" in Gmail has the category "Sync" in Outlook, and removing either
/// removes both.
/// </summary>
public static class TwoWayPlanner
{
    public sealed record Input(
        IReadOnlyList<Contact> Outlook,
        IReadOnlyList<TargetContact> Gmail,
        IReadOnlyDictionary<string, LinkState> Links,
        SyncSettings Sync,
        SafetyOptions Safety,
        bool AllowLargeDeletes = false,
        IReadOnlyCollection<MatchDecision>? Decisions = null,
        IReadOnlyCollection<DuplicateCandidate>? PendingDuplicates = null);

    private static readonly JsonSerializerOptions BaseJsonOptions = new();

    /// <summary>A contact's content only: no identity, folder or metadata.</summary>
    private static Contact Strip(Contact c) =>
        ContactNormalizer.Normalize(c with { SourceId = "", FolderPath = null, FolderId = null, LinkedId = null, ModifiedUtc = null });

    /// <summary>The Gmail contact as two-way compares it: its labels reduced to the ones that sync with Outlook categories.</summary>
    public static Contact GmailContent(TargetContact g, IReadOnlySet<string> folderLabels) =>
        Strip(g.Data with
        {
            Categories = GmailLabels.ToOutlookCategories(g.Data.Categories, scopeLabel: null).Where(l => !folderLabels.Contains(l)).ToList(),
        });

    public static Contact OutlookContent(Contact o) => Strip(o);

    public static string GmailHash(Contact content) => ContentHasher.Compute(content);
    public static string OutlookHash(Contact c) => MirrorToOutlookPlanner.Hash(c);

    public static string ToBaseJson(Contact result) => JsonSerializer.Serialize(Strip(result), BaseJsonOptions);

    public static Contact? FromBaseJson(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try { return JsonSerializer.Deserialize<Contact>(json, BaseJsonOptions); }
        catch (JsonException) { return null; }
    }

    public static IReadOnlySet<string> FolderLabels(IEnumerable<Contact> outlook) =>
        outlook.Select(o => o.FolderPath).OfType<string>().Where(f => f.Length > 0).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public static SyncPlan Plan(Input input)
    {
        var (outlook, gmail, links, sync, safety, allowLargeDeletes, decisions, pending) = input;
        var folderLabels = FolderLabels(outlook);
        var ops = new List<TwoWayOp>();
        var gmailDeletes = new List<DeleteOp>();
        var outlookDeletes = new List<OutlookDeleteOp>();
        var gmailUnlinks = new List<TargetContact>();
        var outlookUnlinks = new List<Contact>();
        var unchanged = 0;

        var pairing = Pairing.Build(outlook, gmail, links);
        Contact G(TargetContact g) => GmailContent(g, folderLabels);

        // Extra copies (e.g. from an interrupted run) are removed on the side that has them.
        foreach (var extra in pairing.ExtraOutlook) outlookDeletes.Add(new OutlookDeleteOp(extra, DeleteReason.DuplicateManagedCopy));
        foreach (var extra in pairing.ExtraGmail) gmailDeletes.Add(new DeleteOp(extra, DeleteReason.DuplicateManagedCopy));

        // Pairs.
        foreach (var (o, g) in pairing.Pairs)
        {
            if (!sync.OutlookScope.Includes(o) && !sync.GmailScope.Includes(g.Data))
            {
                if (o.LinkedId is not null) outlookUnlinks.Add(o);
                if (g.ManagedSourceId is not null) gmailUnlinks.Add(g);
                continue;
            }

            links.TryGetValue(o.SourceId, out var link);
            if (link?.ResourceName != g.ResourceName) link = null;
            var op = PlanPair(o, g, G(g), link, sync);
            // Pairs with nothing to write are still listed when their link record needs saving (first two-way run,
            // or a side changed in a way that merged into nothing new), so the base stays current.
            if (op.WriteOutlook || op.WriteGmail || !op.LinkOnly || link?.BaseJson is null
                || link.OutlookHash != OutlookHash(o) || link.GmailHash != GmailHash(G(g)))
                ops.Add(op);
            if (!op.WriteOutlook && !op.WriteGmail) unchanged++;
        }

        // Deleted on one side: delete on the other, unless edited there since the last sync.
        var removedFromGmail = 0;
        foreach (var o in pairing.DanglingOutlook)
        {
            if (links.TryGetValue(o.SourceId, out var l) && l.BaseJson is not null && l.OutlookHash != OutlookHash(o))
                outlookUnlinks.Add(o);
            else
            {
                outlookDeletes.Add(new OutlookDeleteOp(o, DeleteReason.RemovedFromGmail));
                removedFromGmail++;
            }
        }

        var removedFromOutlook = 0;
        var newGmail = new List<TargetContact>();
        foreach (var g in pairing.UnpairedGmail)
        {
            if (g.ManagedSourceId is null)
            {
                newGmail.Add(g);
                continue;
            }
            if (links.TryGetValue(g.ManagedSourceId, out var l) && l.BaseJson is not null && l.GmailHash != GmailHash(G(g)))
                gmailUnlinks.Add(g);
            else
            {
                gmailDeletes.Add(new DeleteOp(g, DeleteReason.RemovedFromOutlook));
                removedFromOutlook++;
            }
        }

        // New contacts: adopt a merge the user chose, wait for review if it may be a duplicate, otherwise copy.
        var merges = (decisions ?? []).Where(d => d.Kind.IsMerge())
            .GroupBy(d => d.GmailResourceName, StringComparer.Ordinal)
            .ToDictionary(grp => grp.Key, grp => grp.OrderBy(d => d.DecidedUtc).First(), StringComparer.Ordinal);
        var newOutlook = pairing.UnpairedOutlook.ToDictionary(o => o.SourceId, StringComparer.Ordinal);
        var pairedOutlook = pairing.Pairs.ToDictionary(p => p.Outlook.SourceId, p => p.Gmail, StringComparer.Ordinal);
        var waitingOutlook = (pending ?? []).Select(p => p.Outlook.SourceId).ToHashSet(StringComparer.Ordinal);
        var waitingGmail = (pending ?? []).Select(p => p.Gmail.ResourceName).ToHashSet(StringComparer.Ordinal);
        var adopted = new HashSet<string>(StringComparer.Ordinal);
        var awaiting = 0;

        foreach (var g in newGmail)
        {
            if (merges.TryGetValue(g.ResourceName, out var d))
            {
                var mergeOp = new MergeOp(d.Key, g.ResourceName);
                if (newOutlook.TryGetValue(d.SourceId, out var o) && adopted.Add(o.SourceId))
                {
                    var result = ContactMerge.Combine(
                        ContactMerge.GmailFirst(sync, o, g.Data) ? G(g) : OutlookContent(o),
                        ContactMerge.GmailFirst(sync, o, g.Data) ? OutlookContent(o) : G(g));
                    ops.Add(Writes(o, g, result, G(g), outlookUnchanged: false, gmailUnchanged: false, [], mergeOp));
                    continue;
                }
                if (pairedOutlook.ContainsKey(d.SourceId))
                {
                    // Merged into a person who's already synced: the duplicate review already copied its details
                    // to the Outlook contact, so this extra Gmail contact goes.
                    gmailDeletes.Add(new DeleteOp(g, DeleteReason.MergedIntoOutlook));
                    continue;
                }
            }
            if (!sync.GmailScope.Includes(g.Data)) continue;
            if (waitingGmail.Contains(g.ResourceName)) { awaiting++; continue; }
            ops.Add(new TwoWayOp(null, g, G(g), WriteOutlook: true, WriteGmail: true, []));
        }

        foreach (var o in newOutlook.Values.Where(o => !adopted.Contains(o.SourceId)))
        {
            if (!sync.OutlookScope.Includes(o)) continue;
            if (waitingOutlook.Contains(o.SourceId)) { awaiting++; continue; }
            ops.Add(new TwoWayOp(o, null, OutlookContent(o), WriteOutlook: false, WriteGmail: true, []));
        }

        // Holds.
        var synced = pairing.Pairs.Count + pairing.DanglingOutlook.Count + pairing.UnpairedGmail.Count(g => g.ManagedSourceId is not null);
        string? hold = null;
        if (!allowLargeDeletes && synced > 0)
        {
            var limit = Math.Max(safety.MinDeletesBeforeHold, (int)Math.Floor(synced * safety.MaxDeleteFraction));
            if (gmail.Count == 0)
                hold = $"Gmail returned no contacts, but {synced} contacts are synced. This usually means a sign-in or permissions problem, not a real deletion.";
            else if (outlook.Count == 0)
                hold = $"Outlook returned no contacts, but {synced} contacts are synced. This usually means a sign-in or permissions problem, not a real deletion.";
            else if (removedFromOutlook > limit)
                hold = $"This sync would delete {removedFromOutlook} of {synced} synced contacts from Gmail (limit {limit}). Confirm before deleting.";
            else if (removedFromGmail > limit)
                hold = $"This sync would delete {removedFromGmail} of {synced} synced contacts from Outlook (limit {limit}). Confirm before deleting.";
        }

        var warnings = new List<string>();
        if (awaiting > 0)
            warnings.Add($"{awaiting} new contacts look like someone on the other side; they're copied once the possible duplicates are reviewed.");

        return Assemble(ops, gmailDeletes, outlookDeletes, gmailUnlinks, outlookUnlinks, unchanged, synced, warnings, hold, awaiting,
            merges: ops.Select(o => o.Merge).OfType<MergeOp>()
                .Concat(gmailDeletes.Where(d => d.Reason == DeleteReason.MergedIntoOutlook)
                    .Select(d => new MergeOp(merges[d.Existing.ResourceName].Key, d.Existing.ResourceName)))
                .ToList());
    }

    /// <summary>Plans one synced pair.</summary>
    public static TwoWayOp PlanPair(Contact o, TargetContact g, Contact gContent, LinkState? link, SyncSettings sync)
    {
        var oContent = OutlookContent(o);
        var stored = FromBaseJson(link?.BaseJson);
        Contact @base;
        bool outlookUnchanged, gmailUnchanged;
        if (stored is not null)
        {
            @base = stored;
            outlookUnchanged = link!.OutlookHash == OutlookHash(o);
            gmailUnchanged = link.GmailHash == GmailHash(gContent);
        }
        else
        {
            // First two-way sync of this pair: start from the side that was the master copy until now.
            var gmailWasMaster = link?.OutlookHash is not null;
            @base = gmailWasMaster ? gContent : oContent;
            outlookUnchanged = !gmailWasMaster;
            gmailUnchanged = gmailWasMaster;
        }

        var gmailWins = ContactMerge.GmailFirst(sync, o, g.Data);
        var (result, conflicts) = ThreeWayMerge.Merge(
            @base,
            outlookUnchanged ? OutlookShape.Project(@base) : oContent,
            gmailUnchanged ? @base : gContent,
            gmailWins);
        return Writes(o, g, result, gContent, outlookUnchanged, gmailUnchanged, conflicts, merge: null, @base);
    }

    private static TwoWayOp Writes(Contact o, TargetContact g, Contact result, Contact gContent, bool outlookUnchanged, bool gmailUnchanged,
        IReadOnlyList<FieldConflict> conflicts, MergeOp? merge, Contact? @base = null)
    {
        // When a side is unchanged but stores the contact slightly differently from the base, compare with the base,
        // so the difference in storage alone never causes a write.
        var writeOutlook = outlookUnchanged && @base is not null
            ? OutlookHash(result) != OutlookHash(@base)
            : OutlookHash(result) != OutlookHash(o);
        var writeGmail = (gmailUnchanged && @base is not null
                             ? GmailHash(result) != GmailHash(@base)
                             : GmailHash(result) != GmailHash(gContent))
                         || g.ManagedSourceId != o.SourceId;
        return new TwoWayOp(o, g, result, writeOutlook, writeGmail, conflicts, merge);
    }

    /// <summary>What Gmail should hold for a pair: the merged details, the Outlook folder as a label, and the Outlook
    /// ID as ContactSync's marker.</summary>
    public static Contact GmailDesired(Contact result, string outlookId, string? outlookFolder) =>
        result with { SourceId = outlookId, FolderPath = outlookFolder };

    /// <summary>What Outlook should hold for a pair: the merged details fitted to Outlook's slots.</summary>
    public static Contact OutlookDesired(Contact result) => OutlookShape.Project(result with { FolderPath = null });

    private static SyncPlan Assemble(
        List<TwoWayOp> ops, List<DeleteOp> gmailDeletes, List<OutlookDeleteOp> outlookDeletes,
        List<TargetContact> gmailUnlinks, List<Contact> outlookUnlinks, int unchanged, int synced,
        List<string> warnings, string? hold, int awaiting, IReadOnlyList<MergeOp> merges)
    {
        // The same changes, in the lists reports and the review window show.
        var gmailCreates = new List<CreateOp>();
        var gmailUpdates = new List<UpdateOp>();
        var outlookCreates = new List<OutlookCreateOp>();
        var outlookUpdates = new List<OutlookUpdateOp>();
        foreach (var op in ops)
        {
            var reason = op.Merge is not null ? UpdateReason.Adopted : UpdateReason.ContentChanged;
            if (op.WriteGmail && op.Outlook is not null)
            {
                var desired = GmailDesired(op.Result, op.Outlook.SourceId, op.Outlook.FolderPath);
                if (op.Gmail is null) gmailCreates.Add(new CreateOp(desired, ContentHasher.Compute(desired)));
                else gmailUpdates.Add(new UpdateOp(op.Gmail, desired, ContentHasher.Compute(desired), reason));
            }
            if (op.WriteOutlook && op.Gmail is not null)
            {
                var desired = OutlookDesired(op.Result);
                if (op.Outlook is null) outlookCreates.Add(new OutlookCreateOp(op.Gmail, desired, OutlookHash(desired)));
                else outlookUpdates.Add(new OutlookUpdateOp(op.Outlook, op.Gmail, desired, OutlookHash(desired), reason));
            }
        }

        return new SyncPlan(gmailCreates, gmailUpdates, gmailDeletes, unchanged, synced, 0, warnings, hold)
        {
            Merges = merges,
            GmailUnlinks = gmailUnlinks,
            Outlook = new OutlookChanges { Creates = outlookCreates, Updates = outlookUpdates, Deletes = outlookDeletes, Unlinks = outlookUnlinks },
            TwoWay = ops,
            AwaitingReview = awaiting,
            IsTwoWay = true,
        };
    }
}
