using System.Diagnostics;
using System.Text.Json;
using ContactSync.Core.Abstractions;
using ContactSync.Core.Infrastructure;
using ContactSync.Core.Matching;
using ContactSync.Core.Model;
using ContactSync.Core.Planning;
using Microsoft.Extensions.Logging;

namespace ContactSync.Core.Engine;

public enum SyncMode { DryRun, Apply }

public enum SyncOutcome
{
    /// <summary>Plan computed and reported; nothing written.</summary>
    DryRun,
    /// <summary>Changes written to Gmail.</summary>
    Applied,
    /// <summary>Everything already in sync.</summary>
    NoChanges,
    /// <summary>A safety gate stopped the run; nothing written.</summary>
    Held,
    /// <summary>The very first real sync needs explicit approval of the dry-run report.</summary>
    NeedsFirstSyncApproval,
}

public sealed record SyncRequest(SyncMode Mode, bool AllowLargeDeletes = false, bool ApproveFirstSync = false);

public sealed record SyncResult(
    SyncOutcome Outcome,
    SyncPlan Plan,
    string? ReportPath,
    IReadOnlyList<string> BackupFiles,
    TimeSpan Duration)
{
    /// <summary>Gmail-only contacts that look like Outlook contacts and haven't been reviewed yet.</summary>
    public IReadOnlyList<DuplicateCandidate> Duplicates { get; init; } = [];
}

public static class StateKeys
{
    public const string GoogleAccountId = "google.accountId";
    public const string GoogleAccountName = "google.accountName";
    public const string MicrosoftAccountId = "microsoft.accountId";
    public const string MicrosoftAccountName = "microsoft.accountName";
    public const string FirstSyncApproved = "firstSyncApproved";
    public const string LastBackupUtc = "lastBackupUtc";
    public const string LastSuccessUtc = "lastSuccessUtc";
    public const string OwnedLabels = "ownedLabels";
    /// <summary><see cref="SyncSettings.Signature"/> of the settings the user last approved a sync preview for.</summary>
    public const string ApprovedSignature = "approvedSyncSignature";
    public const string LastOutlookBackupUtc = "lastOutlookBackupUtc";
}

public sealed class SyncEngine(
    IContactSource source,
    IContactTarget target,
    ISyncStateStore state,
    AppSettings settings,
    AppPaths paths,
    ILogger<SyncEngine> log)
{
    public async Task<SyncResult> RunAsync(SyncRequest request, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var runId = state.StartRun(request.Mode.ToString());
        try
        {
            var result = await RunCoreAsync(request, ct).ConfigureAwait(false);
            var summary = result.Plan.Summary + (result.Duplicates.Count > 0 ? $", possible duplicates to review {result.Duplicates.Count}" : "");
            state.FinishRun(runId, result.Outcome.ToString(), summary);
            if (result.Outcome is SyncOutcome.Applied or SyncOutcome.NoChanges)
                state.SetValue(StateKeys.LastSuccessUtc, DateTimeOffset.UtcNow.ToString("O"));
            return result with { Duration = sw.Elapsed };
        }
        catch (Exception ex)
        {
            state.FinishRun(runId, "Failed", $"{ex.GetType().Name}: {ex.Message}");
            throw;
        }
    }

    private async Task<SyncResult> RunCoreAsync(SyncRequest request, CancellationToken ct)
    {
        var apply = request.Mode == SyncMode.Apply;

        // 1. Make sure both accounts are the ones this install is bound to.
        var msAccount = await source.GetAccountAsync(ct).ConfigureAwait(false);
        var gAccount = await target.GetAccountAsync(ct).ConfigureAwait(false);
        CheckBinding(AccountKind.Microsoft, StateKeys.MicrosoftAccountId, StateKeys.MicrosoftAccountName, msAccount, bind: apply);
        CheckBinding(AccountKind.Google, StateKeys.GoogleAccountId, StateKeys.GoogleAccountName, gAccount, bind: apply);
        var sync = settings.Sync;
        log.LogInformation(sync.Direction switch
        {
            SyncDirection.GmailToOutlook => "Syncing Gmail ({Google}) → Outlook ({Ms}), mode {Mode}",
            SyncDirection.TwoWay => "Syncing Outlook ({Ms}) ⇄ Gmail ({Google}), mode {Mode}",
            _ => "Syncing Outlook ({Ms}) → Gmail ({Google}), mode {Mode}",
        }, sync.Direction == SyncDirection.GmailToOutlook ? gAccount.DisplayName : msAccount.DisplayName,
           sync.Direction == SyncDirection.GmailToOutlook ? msAccount.DisplayName : gAccount.DisplayName, request.Mode);

        // 2. Read both sides completely.
        var outlookAll = await source.ReadAllAsync(ct).ConfigureAwait(false);
        var gmail = await target.ReadAllAsync(ct).ConfigureAwait(false);
        log.LogInformation("Read {Outlook} Outlook contacts and {Gmail} Gmail contacts", outlookAll.Count, gmail.Count);

        // 3. Plan, and look for contacts on the receiving side that may be the same people.
        var links = state.GetLinks();
        var decisions = state.GetMatchDecisions();
        SyncPlan plan;
        IReadOnlyList<DuplicateCandidate> duplicates;
        IReadOnlyList<Contact> outlook = outlookAll;
        switch (sync.Direction)
        {
            case SyncDirection.OutlookToGmail:
            {
                IReadOnlySet<string>? outOfScope = null;
                if (sync.OutlookScope.Mode != ScopeMode.All)
                {
                    outlook = outlookAll.Where(sync.OutlookScope.Includes).ToList();
                    outOfScope = outlookAll.Where(c => !sync.OutlookScope.Includes(c)).Select(c => c.SourceId).ToHashSet(StringComparer.Ordinal);
                    log.LogInformation("{InScope} of {All} Outlook contacts are in the sync scope", outlook.Count, outlookAll.Count);
                }
                plan = SyncPlanner.Plan(outlook, gmail, links, settings.Safety, request.AllowLargeDeletes, decisions, outOfScope);
                duplicates = DuplicateMatcher.Find(outlook, gmail, decisions);
                break;
            }
            case SyncDirection.GmailToOutlook:
            {
                plan = MirrorToOutlookPlanner.Plan(outlookAll, gmail, links, sync.GmailScope, settings.Safety, request.AllowLargeDeletes, decisions);
                var pairing = Pairing.Build(outlookAll, gmail, links);
                var incoming = pairing.UnpairedGmail.Where(g => sync.GmailScope.Includes(g.Data)).Select(g => g with { ManagedSourceId = null }).ToList();
                duplicates = DuplicateMatcher.Find(pairing.UnpairedOutlook, incoming, decisions);
                break;
            }
            default:
            {
                // Possible duplicates among the contacts that would be copied either way; they wait for review.
                var pairing = Pairing.Build(outlookAll, gmail, links);
                var newOutlook = pairing.UnpairedOutlook.Where(sync.OutlookScope.Includes).ToList();
                var newGmail = pairing.UnpairedGmail.Where(g => g.ManagedSourceId is null && sync.GmailScope.Includes(g.Data)).ToList();
                duplicates = DuplicateMatcher.Find(newOutlook, newGmail, decisions);
                plan = TwoWayPlanner.Plan(new TwoWayPlanner.Input(outlookAll, gmail, links, sync, settings.Safety, request.AllowLargeDeletes, decisions, duplicates));
                break;
            }
        }
        foreach (var w in plan.Warnings) log.LogWarning("{Warning}", w);
        log.LogInformation("Plan: {Summary}", plan.Summary);
        if (duplicates.Count > 0)
            log.LogInformation("{Count} possible duplicates to review ({Likely} likely)", duplicates.Count, duplicates.Count(d => d.Strength == MatchStrength.Likely));

        var result = await DecideAndExecuteAsync(request, plan, outlook, outlookAll, gmail, links, decisions, ct).ConfigureAwait(false);
        return result with { Duplicates = duplicates };
    }

    /// <summary>Whether the user approved a sync with the current settings. An install approved before sync settings
    /// existed counts as approved for the defaults (Outlook → Gmail, everything in scope).</summary>
    private bool IsApproved() => IsApproved(state, settings.Sync);

    /// <inheritdoc cref="IsApproved()"/>
    public static bool IsApproved(ISyncStateStore state, SyncSettings sync)
    {
        if (state.GetValue(StateKeys.FirstSyncApproved) != "true") return false;
        var approved = state.GetValue(StateKeys.ApprovedSignature) ?? new SyncSettings().Signature();
        return approved == sync.Signature();
    }

    private void MarkApproved()
    {
        state.SetValue(StateKeys.FirstSyncApproved, "true");
        state.SetValue(StateKeys.ApprovedSignature, settings.Sync.Signature());
    }

    private async Task<SyncResult> DecideAndExecuteAsync(
        SyncRequest request, SyncPlan plan, IReadOnlyList<Contact> outlook, IReadOnlyList<Contact> outlookAll, IReadOnlyList<TargetContact> gmail,
        IReadOnlyDictionary<string, LinkState> links, IReadOnlyList<MatchDecision> decisions, CancellationToken ct)
    {
        var apply = request.Mode == SyncMode.Apply;

        var firstSyncApproved = IsApproved();

        if (plan.IsHeld)
        {
            log.LogWarning("Sync held: {Reason}", plan.HoldReason);
            return new SyncResult(SyncOutcome.Held, plan, WriteReport(plan, "held"), [], TimeSpan.Zero);
        }

        if (!apply)
            return new SyncResult(SyncOutcome.DryRun, plan, WriteReport(plan, "dry-run"), [], TimeSpan.Zero);

        if (!firstSyncApproved && !request.ApproveFirstSync)
        {
            log.LogWarning("First sync not yet approved; wrote a dry-run report instead of changing Gmail.");
            return new SyncResult(SyncOutcome.NeedsFirstSyncApproval, plan, WriteReport(plan, "first-sync"), [], TimeSpan.Zero);
        }

        if (settings.Sync.Direction == SyncDirection.TwoWay)
            return await ExecuteTwoWayAsync(request, plan, outlookAll, gmail, firstSyncApproved, ct).ConfigureAwait(false);
        if (settings.Sync.Direction != SyncDirection.OutlookToGmail)
            return await ExecuteOutlookAsync(request, plan, outlookAll, firstSyncApproved, ct).ConfigureAwait(false);

        // Heal local state from the markers on Google, so EditedInGmail detection works after a lost DB.
        HealLinks(gmail, links);
        ForgetStaleMerges(gmail, decisions);

        if (!plan.HasChanges)
        {
            MarkApproved();
            return new SyncResult(SyncOutcome.NoChanges, plan, null, [], TimeSpan.Zero);
        }

        // 4. Back up before writing: first real sync, overdue weekly backup, an override of the deletion hold,
        //    or merges (which change or remove Gmail contacts ContactSync didn't create).
        var backups = await BackupIfDueAsync(force: !firstSyncApproved || request.AllowLargeDeletes || plan.Merges.Count > 0, ct).ConfigureAwait(false);

        // 5. Execute.
        await ExecuteAsync(plan, outlook, ct).ConfigureAwait(false);
        MarkApproved();

        return new SyncResult(SyncOutcome.Applied, plan, null, backups, TimeSpan.Zero);
    }

    /// <summary>Gmail → Outlook. Each write updates the local link record straight away, so an interrupted run
    /// leaves consistent state and the next run carries on.</summary>
    private async Task<SyncResult> ExecuteOutlookAsync(SyncRequest request, SyncPlan plan, IReadOnlyList<Contact> outlookAll, bool approved, CancellationToken ct)
    {
        var writer = source as IWritableContactSource
                     ?? throw new InvalidOperationException("This Outlook connection can't write contacts.");
        var o = plan.Outlook;

        if (!plan.HasChanges)
        {
            await ApplyLinkOpsAsync(writer, o.Links, ct).ConfigureAwait(false);
            MarkApproved();
            return new SyncResult(SyncOutcome.NoChanges, plan, null, [], TimeSpan.Zero);
        }

        var backups = BackupOutlookIfDue(outlookAll, force: !approved || request.AllowLargeDeletes || o.Deletes.Count > 0 || plan.Merges.Count > 0);

        foreach (var d in o.Deletes)
        {
            await writer.DeleteAsync(d.Existing.SourceId, ct).ConfigureAwait(false);
            state.RemoveLinksBySourceId([d.Existing.SourceId]);
        }
        if (o.Deletes.Count > 0) log.LogInformation("Deleted {Count} contacts from Outlook", o.Deletes.Count);

        foreach (var u in o.Updates)
        {
            var stored = await writer.UpdateAsync(u.Existing.SourceId, u.Desired, u.Gmail.ResourceName, ct).ConfigureAwait(false);
            state.UpsertLinks([OutlookLink(stored.SourceId, u.Gmail.ResourceName, u.Hash, stored)]);
        }
        if (o.Updates.Count > 0)
            log.LogInformation("Updated {Count} Outlook contacts ({Edited} had been edited in Outlook, {Adopted} existing Outlook contacts linked)",
                o.Updates.Count, o.Updates.Count(u => u.Reason == UpdateReason.EditedInOutlook), o.Updates.Count(u => u.Reason == UpdateReason.Adopted));

        foreach (var c in o.Creates)
        {
            var stored = await writer.CreateAsync(c.Desired, c.Gmail.ResourceName, folderId: null, ct).ConfigureAwait(false);
            state.UpsertLinks([OutlookLink(stored.SourceId, c.Gmail.ResourceName, c.Hash, stored)]);
        }
        if (o.Creates.Count > 0) log.LogInformation("Created {Count} Outlook contacts", o.Creates.Count);

        foreach (var u in o.Unlinks)
        {
            await writer.SetLinkAsync(u.SourceId, null, ct).ConfigureAwait(false);
            state.RemoveLinksBySourceId([u.SourceId]);
        }
        if (o.Unlinks.Count > 0) log.LogInformation("Stopped syncing {Count} Outlook contacts whose Gmail contact left the sync scope", o.Unlinks.Count);

        await ApplyLinkOpsAsync(writer, o.Links, ct).ConfigureAwait(false);
        if (plan.Merges.Count > 0) state.RemoveMatchDecisions(plan.Merges.Select(m => m.Decision));
        MarkApproved();
        return new SyncResult(SyncOutcome.Applied, plan, null, backups, TimeSpan.Zero);
    }

    /// <summary>
    /// Two-way. Order: back up both sides; deletes and unlinks; then each pair's writes. New contacts are created on
    /// the receiving side with ContactSync's marker, then the marker is set on the side they came from. The link
    /// record (with the new base) is saved after each pair, so an interrupted run leaves consistent state: the next
    /// run pairs the halves through their markers and carries on.
    /// </summary>
    private async Task<SyncResult> ExecuteTwoWayAsync(SyncRequest request, SyncPlan plan, IReadOnlyList<Contact> outlookAll,
        IReadOnlyList<TargetContact> gmailAll, bool approved, CancellationToken ct)
    {
        var writer = source as IWritableContactSource
                     ?? throw new InvalidOperationException("This Outlook connection can't write contacts.");
        var sync = settings.Sync;
        var folderLabels = TwoWayPlanner.FolderLabels(outlookAll);
        Contact G(TargetContact g) => TwoWayPlanner.GmailContent(g, folderLabels);

        if (!plan.HasChanges)
        {
            foreach (var op in plan.TwoWay)
            {
                var o = op.Outlook!;
                if (o.LinkedId != op.Gmail!.ResourceName)
                {
                    await writer.SetLinkAsync(o.SourceId, op.Gmail.ResourceName, ct).ConfigureAwait(false);
                    o = o with { LinkedId = op.Gmail.ResourceName };
                }
                SaveTwoWayLink(o, op.Gmail, op.Result, G);
            }
            MarkApproved();
            return new SyncResult(SyncOutcome.NoChanges, plan, null, [], TimeSpan.Zero);
        }

        var force = !approved || request.AllowLargeDeletes || plan.Merges.Count > 0;
        var backups = new List<string>();
        if (plan.Creates.Count + plan.Updates.Count + plan.Deletes.Count + plan.GmailUnlinks.Count > 0)
            backups.AddRange(await BackupIfDueAsync(force || plan.Deletes.Count > 0, ct).ConfigureAwait(false));
        if (plan.Outlook.Count > 0)
            backups.AddRange(BackupOutlookIfDue(outlookAll, force || plan.Outlook.Deletes.Count > 0));

        // Labels: every category the merged contacts carry plus their folders, and every label managed before.
        var gmailWrites = plan.TwoWay.Where(o => o.WriteGmail && o.Outlook is not null).ToList();
        var desiredLabels = gmailWrites.SelectMany(o => TwoWayPlanner.GmailDesired(o.Result, o.Outlook!.SourceId, o.Outlook.FolderPath).Labels)
            .Concat(plan.TwoWay.Where(o => o.Outlook is null).SelectMany(o => o.Result.Categories))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var owned = desiredLabels.Concat(LoadOwnedLabels()).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        await target.PrepareLabelsAsync(desiredLabels, owned, ct).ConfigureAwait(false);
        state.SetValue(StateKeys.OwnedLabels, JsonSerializer.Serialize(owned));

        // Deletes and unlinks.
        foreach (var d in plan.Outlook.Deletes)
        {
            await writer.DeleteAsync(d.Existing.SourceId, ct).ConfigureAwait(false);
            state.RemoveLinksBySourceId([d.Existing.SourceId]);
        }
        foreach (var u in plan.Outlook.Unlinks)
        {
            await writer.SetLinkAsync(u.SourceId, null, ct).ConfigureAwait(false);
            state.RemoveLinksBySourceId([u.SourceId]);
        }
        foreach (var group in plan.Deletes.GroupBy(d => d.Reason == DeleteReason.MergedIntoOutlook))
            foreach (var chunk in group.Chunk(target.MaxBatchSize))
            {
                await target.DeleteAsync(chunk.Select(d => d.Existing).ToList(), userApprovedGmailOnly: group.Key, ct).ConfigureAwait(false);
                state.RemoveLinksByResourceName(chunk.Select(d => d.Existing.ResourceName));
            }
        foreach (var chunk in plan.GmailUnlinks.Chunk(target.MaxBatchSize))
        {
            await target.UnlinkAsync(chunk, ct).ConfigureAwait(false);
            state.RemoveLinksByResourceName(chunk.Select(t => t.ResourceName));
        }

        // New in Gmail → create in Outlook first (marked with the Gmail contact), so the Gmail write below can carry
        // the new Outlook ID.
        var outlookFor = new Dictionary<TwoWayOp, Contact>(ReferenceEqualityComparer.Instance);
        foreach (var op in plan.TwoWay)
        {
            if (op.Outlook is not null) { outlookFor[op] = op.Outlook; continue; }
            outlookFor[op] = await writer.CreateAsync(TwoWayPlanner.OutlookDesired(op.Result), op.Gmail!.ResourceName, folderId: null, ct).ConfigureAwait(false);
        }

        // Gmail writes, in batches: creates for contacts new in Outlook, updates for the rest.
        var gmailFor = new Dictionary<TwoWayOp, TargetContact>(ReferenceEqualityComparer.Instance);
        foreach (var op in plan.TwoWay.Where(o => !o.WriteGmail)) gmailFor[op] = op.Gmail!;
        foreach (var chunk in plan.TwoWay.Where(o => o.WriteGmail && o.Gmail is null).Chunk(target.MaxBatchSize))
        {
            var created = await target.CreateAsync(chunk.Select(o => GmailOp(o, outlookFor[o])).Cast<CreateOp>().ToList(), ct).ConfigureAwait(false);
            var bySource = created.Where(t => t.ManagedSourceId is not null).ToDictionary(t => t.ManagedSourceId!, StringComparer.Ordinal);
            foreach (var op in chunk)
                if (bySource.TryGetValue(outlookFor[op].SourceId, out var t)) gmailFor[op] = t;
        }
        foreach (var chunk in plan.TwoWay.Where(o => o.WriteGmail && o.Gmail is not null).Chunk(target.MaxBatchSize))
        {
            var updated = await target.UpdateAsync(chunk.Select(o => GmailOp(o, outlookFor[o])).Cast<UpdateOp>().ToList(), ct).ConfigureAwait(false);
            var byName = updated.ToDictionary(t => t.ResourceName, StringComparer.Ordinal);
            foreach (var op in chunk)
                if (byName.TryGetValue(op.Gmail!.ResourceName, out var t)) gmailFor[op] = t;
        }

        // Outlook writes for existing contacts (content and/or marker), then save each pair's link.
        foreach (var op in plan.TwoWay)
        {
            if (!gmailFor.TryGetValue(op, out var g)) continue; // its Gmail write failed; the next run retries
            var o = outlookFor[op];
            if (op.Outlook is not null)
            {
                if (op.WriteOutlook) o = await writer.UpdateAsync(o.SourceId, TwoWayPlanner.OutlookDesired(op.Result), g.ResourceName, ct).ConfigureAwait(false);
                else if (o.LinkedId != g.ResourceName)
                {
                    await writer.SetLinkAsync(o.SourceId, g.ResourceName, ct).ConfigureAwait(false);
                    o = o with { LinkedId = g.ResourceName };
                }
            }
            SaveTwoWayLink(o, g, op.Result, G);
        }

        log.LogInformation("Two-way sync: Gmail {GC} created, {GU} updated, {GD} deleted; Outlook {OC} created, {OU} updated, {OD} deleted; {Conflicts} conflicts",
            plan.Creates.Count, plan.Updates.Count, plan.Deletes.Count, plan.Outlook.Creates.Count, plan.Outlook.Updates.Count, plan.Outlook.Deletes.Count, plan.ConflictCount);
        foreach (var op in plan.TwoWay)
            foreach (var c in op.Conflicts)
                log.LogInformation("Conflict for {Contact}: {Field} changed on both sides; kept {Winner}'s", op.Result.BestName, c.Field, c.Winner);

        if (plan.Merges.Count > 0) state.RemoveMatchDecisions(plan.Merges.Select(m => m.Decision));
        MarkApproved();
        return new SyncResult(SyncOutcome.Applied, plan, null, backups, TimeSpan.Zero);
    }

    private static object GmailOp(TwoWayOp op, Contact outlook)
    {
        var desired = TwoWayPlanner.GmailDesired(op.Result, outlook.SourceId, outlook.FolderPath);
        var hash = ContentHasher.Compute(desired);
        return op.Gmail is null
            ? new CreateOp(desired, hash)
            : new UpdateOp(op.Gmail, desired, hash, op.Merge is not null ? UpdateReason.Adopted : UpdateReason.ContentChanged);
    }

    private void SaveTwoWayLink(Contact outlook, TargetContact gmail, Contact result, Func<TargetContact, Contact> gmailContent) =>
        state.UpsertLinks([new LinkState(outlook.SourceId, gmail.ResourceName, ContentHasher.Compute(result),
            TwoWayPlanner.GmailHash(gmailContent(gmail)), DateTimeOffset.UtcNow,
            BaseJson: TwoWayPlanner.ToBaseJson(result), OutlookHash: TwoWayPlanner.OutlookHash(outlook))]);

    private async Task ApplyLinkOpsAsync(IWritableContactSource writer, IReadOnlyList<OutlookLinkOp> ops, CancellationToken ct)
    {
        foreach (var l in ops)
        {
            if (l.SetMarker) await writer.SetLinkAsync(l.Outlook.SourceId, l.Gmail.ResourceName, ct).ConfigureAwait(false);
            state.UpsertLinks([OutlookLink(l.Outlook.SourceId, l.Gmail.ResourceName, l.Hash, l.Outlook)]);
        }
    }

    private static LinkState OutlookLink(string outlookId, string gmailName, string hash, Contact storedOutlook) =>
        new(outlookId, gmailName, hash, GmailHash: null, DateTimeOffset.UtcNow, BaseJson: null, OutlookHash: MirrorToOutlookPlanner.Hash(storedOutlook));

    /// <summary>Saves every Outlook contact (as read at the start of this run) before ContactSync changes Outlook.</summary>
    private IReadOnlyList<string> BackupOutlookIfDue(IReadOnlyList<Contact> outlook, bool force)
    {
        var last = DateTimeOffset.TryParse(state.GetValue(StateKeys.LastOutlookBackupUtc), out var t) ? t : (DateTimeOffset?)null;
        var due = force || last is null || DateTimeOffset.UtcNow - last > TimeSpan.FromDays(settings.BackupIntervalDays);
        if (!due) return [];

        var dir = Path.Combine(paths.BackupsDir, DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss") + "-outlook");
        Directory.CreateDirectory(dir);
        var json = Path.Combine(dir, "outlook-contacts.json");
        File.WriteAllText(json, JsonSerializer.Serialize(outlook, BackupJson));
        var vcf = Path.Combine(dir, "outlook-contacts.vcf");
        File.WriteAllText(vcf, VCardWriter.Write(outlook));
        state.SetValue(StateKeys.LastOutlookBackupUtc, DateTimeOffset.UtcNow.ToString("O"));
        log.LogInformation("Backed up {Count} Outlook contacts to {Dir}", outlook.Count, dir);
        Prune(paths.BackupsDir, settings.BackupsToKeep * 2, directories: true);
        return [json, vcf];
    }

    private static readonly JsonSerializerOptions BackupJson = new() { WriteIndented = true };

    private void CheckBinding(AccountKind kind, string idKey, string nameKey, AccountInfo actual, bool bind)
    {
        var expected = state.GetValue(idKey);
        if (expected is null)
        {
            if (bind)
            {
                state.SetValue(idKey, actual.Id);
                state.SetValue(nameKey, actual.DisplayName);
                log.LogInformation("Bound {Kind} account {Name}", kind, actual.DisplayName);
            }
            return;
        }
        if (!string.Equals(expected, actual.Id, StringComparison.Ordinal))
            throw new AccountMismatchException(kind, state.GetValue(nameKey) ?? expected, actual.DisplayName);
    }

    /// <summary>Merge decisions for Gmail contacts that are gone or already synced have nothing left to do.</summary>
    private void ForgetStaleMerges(IReadOnlyList<TargetContact> gmail, IReadOnlyList<MatchDecision> decisions)
    {
        var gmailOnly = gmail.Where(t => !t.IsManaged).Select(t => t.ResourceName).ToHashSet(StringComparer.Ordinal);
        var stale = decisions.Where(d => d.Kind == MatchDecisionKind.Merge && !gmailOnly.Contains(d.GmailResourceName)).Select(d => d.Key).ToList();
        if (stale.Count == 0) return;
        state.RemoveMatchDecisions(stale);
        log.LogInformation("Cleared {Count} completed merge decisions", stale.Count);
    }

    /// <summary>Forget which accounts this install is bound to (after a deliberate account change).</summary>
    public static void UnbindAccounts(ISyncStateStore state)
    {
        foreach (var key in new[] { StateKeys.GoogleAccountId, StateKeys.GoogleAccountName, StateKeys.MicrosoftAccountId, StateKeys.MicrosoftAccountName })
            state.SetValue(key, null);
        state.ClearLinks();
        state.ClearMatchDecisions();
        state.SetValue(StateKeys.FirstSyncApproved, null);
        state.SetValue(StateKeys.ApprovedSignature, null);
    }

    private void HealLinks(IReadOnlyList<TargetContact> gmail, IReadOnlyDictionary<string, LinkState> links)
    {
        // Fill in links that are missing entirely, or that predate the Gmail fingerprint.
        var missing = gmail
            .Where(t => t.IsManaged && t.ManagedHash is not null)
            .Where(t => !links.TryGetValue(t.ManagedSourceId!, out var l) || (l.GmailHash is null && l.ResourceName == t.ResourceName))
            .GroupBy(t => t.ManagedSourceId!)
            .Select(g => g.First())
            .Select(t => new LinkState(t.ManagedSourceId!, t.ResourceName, t.ManagedHash!, ContentHasher.Compute(t.Data), DateTimeOffset.UtcNow))
            .ToList();
        if (missing.Count > 0)
        {
            log.LogInformation("Rebuilt {Count} state links from Gmail markers", missing.Count);
            state.UpsertLinks(missing);
        }
    }

    private async Task ExecuteAsync(SyncPlan plan, IReadOnlyList<Contact> outlook, CancellationToken ct)
    {
        // Labels: every label Outlook currently wants, plus any we've managed before (so stale ones get removed from managed contacts).
        var desiredLabels = outlook.SelectMany(c => c.Labels).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var previouslyOwned = LoadOwnedLabels();
        var owned = desiredLabels.Concat(previouslyOwned).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        await target.PrepareLabelsAsync(desiredLabels, owned, ct).ConfigureAwait(false);
        state.SetValue(StateKeys.OwnedLabels, JsonSerializer.Serialize(owned));

        var batch = target.MaxBatchSize;

        foreach (var chunk in plan.Creates.Chunk(batch))
        {
            var created = await target.CreateAsync(chunk, ct).ConfigureAwait(false);
            state.UpsertLinks(created.Where(t => t.IsManaged).Select(ToLink));
            log.LogInformation("Created {Count} contacts", created.Count);
        }

        foreach (var chunk in plan.Updates.Chunk(batch))
        {
            var updated = await target.UpdateAsync(chunk, ct).ConfigureAwait(false);
            state.UpsertLinks(updated.Where(t => t.IsManaged).Select(ToLink));
            log.LogInformation("Updated {Count} contacts ({Edited} had been edited in Gmail, {Adopted} existing Gmail contacts linked)",
                updated.Count, chunk.Count(u => u.Reason == UpdateReason.EditedInGmail), chunk.Count(u => u.Reason == UpdateReason.Adopted));
        }

        foreach (var chunk in plan.GmailUnlinks.Chunk(batch))
        {
            await target.UnlinkAsync(chunk, ct).ConfigureAwait(false);
            state.RemoveLinksByResourceName(chunk.Select(t => t.ResourceName));
            log.LogInformation("Stopped syncing {Count} Gmail contacts whose Outlook contact left the sync scope", chunk.Length);
        }

        foreach (var group in plan.Deletes.GroupBy(d => d.Reason == DeleteReason.MergedIntoOutlook))
        {
            foreach (var chunk in group.Chunk(batch))
            {
                var victims = chunk.Select(d => d.Existing).ToList();
                await target.DeleteAsync(victims, userApprovedGmailOnly: group.Key, ct).ConfigureAwait(false);
                state.RemoveLinksByResourceName(victims.Select(v => v.ResourceName));
                log.LogInformation(group.Key ? "Removed {Count} merged Gmail duplicates" : "Deleted {Count} contacts from Gmail", victims.Count);
            }
        }

        if (plan.Merges.Count > 0) state.RemoveMatchDecisions(plan.Merges.Select(m => m.Decision));
    }

    private static LinkState ToLink(TargetContact t) =>
        new(t.ManagedSourceId!, t.ResourceName, t.ManagedHash ?? "", ContentHasher.Compute(t.Data), DateTimeOffset.UtcNow);

    private List<string> LoadOwnedLabels()
    {
        var json = state.GetValue(StateKeys.OwnedLabels);
        if (string.IsNullOrEmpty(json)) return [];
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? []; }
        catch (JsonException) { return []; }
    }

    public async Task<IReadOnlyList<string>> BackupNowAsync(CancellationToken ct) =>
        await BackupIfDueAsync(force: true, ct).ConfigureAwait(false);

    private async Task<IReadOnlyList<string>> BackupIfDueAsync(bool force, CancellationToken ct)
    {
        var last = DateTimeOffset.TryParse(state.GetValue(StateKeys.LastBackupUtc), out var t) ? t : (DateTimeOffset?)null;
        var due = force || last is null || DateTimeOffset.UtcNow - last > TimeSpan.FromDays(settings.BackupIntervalDays);
        if (!due) return [];

        var dir = Path.Combine(paths.BackupsDir, DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss"));
        Directory.CreateDirectory(dir);
        var files = await target.ExportBackupAsync(dir, ct).ConfigureAwait(false);
        state.SetValue(StateKeys.LastBackupUtc, DateTimeOffset.UtcNow.ToString("O"));
        log.LogInformation("Backed up Gmail contacts to {Dir}", dir);
        Prune(paths.BackupsDir, settings.BackupsToKeep, directories: true);
        return files;
    }

    private string WriteReport(SyncPlan plan, string kind)
    {
        var path = Path.Combine(paths.ReportsDir, $"{DateTimeOffset.Now:yyyyMMdd-HHmmss}-{kind}.csv");
        SyncReportWriter.WriteCsv(plan, path);
        Prune(paths.ReportsDir, 30, directories: false);
        log.LogInformation("Wrote plan report to {Path}", path);
        return path;
    }

    private static void Prune(string dir, int keep, bool directories)
    {
        var entries = directories
            ? Directory.GetDirectories(dir).Select(p => (FileSystemInfo)new DirectoryInfo(p))
            : Directory.GetFiles(dir).Select(p => (FileSystemInfo)new FileInfo(p));
        foreach (var old in entries.OrderByDescending(e => e.Name, StringComparer.Ordinal).Skip(keep))
        {
            if (old is DirectoryInfo d) d.Delete(recursive: true);
            else old.Delete();
        }
    }
}
