using System.Diagnostics;
using System.Text.Json;
using ContactSync.Core.Abstractions;
using ContactSync.Core.Infrastructure;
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
    TimeSpan Duration);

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
            state.FinishRun(runId, result.Outcome.ToString(), result.Plan.Summary);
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
        log.LogInformation("Syncing Outlook ({Ms}) → Gmail ({Google}), mode {Mode}", msAccount.DisplayName, gAccount.DisplayName, request.Mode);

        // 2. Read both sides completely.
        var outlook = await source.ReadAllAsync(ct).ConfigureAwait(false);
        var gmail = await target.ReadAllAsync(ct).ConfigureAwait(false);
        log.LogInformation("Read {Outlook} Outlook contacts and {Gmail} Gmail contacts", outlook.Count, gmail.Count);

        // 3. Plan.
        var links = state.GetLinks();
        var plan = SyncPlanner.Plan(outlook, gmail, links, settings.Safety, request.AllowLargeDeletes);
        foreach (var w in plan.Warnings) log.LogWarning("{Warning}", w);
        log.LogInformation("Plan: {Summary}", plan.Summary);

        var firstSyncApproved = state.GetValue(StateKeys.FirstSyncApproved) == "true";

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

        // Heal local state from the markers on Google, so EditedInGmail detection works after a lost DB.
        HealLinks(gmail, links);

        if (!plan.HasChanges)
        {
            if (!firstSyncApproved) state.SetValue(StateKeys.FirstSyncApproved, "true");
            return new SyncResult(SyncOutcome.NoChanges, plan, null, [], TimeSpan.Zero);
        }

        // 4. Back up before writing: first real sync, overdue weekly backup, or an override of the deletion hold.
        var backups = await BackupIfDueAsync(force: !firstSyncApproved || request.AllowLargeDeletes, ct).ConfigureAwait(false);

        // 5. Execute.
        await ExecuteAsync(plan, outlook, ct).ConfigureAwait(false);
        if (!firstSyncApproved) state.SetValue(StateKeys.FirstSyncApproved, "true");

        return new SyncResult(SyncOutcome.Applied, plan, null, backups, TimeSpan.Zero);
    }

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

    /// <summary>Forget which accounts this install is bound to (after a deliberate account change).</summary>
    public static void UnbindAccounts(ISyncStateStore state)
    {
        foreach (var key in new[] { StateKeys.GoogleAccountId, StateKeys.GoogleAccountName, StateKeys.MicrosoftAccountId, StateKeys.MicrosoftAccountName })
            state.SetValue(key, null);
        state.ClearLinks();
        state.SetValue(StateKeys.FirstSyncApproved, null);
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
            log.LogInformation("Updated {Count} contacts ({Edited} had been edited in Gmail)",
                updated.Count, chunk.Count(u => u.Reason == UpdateReason.EditedInGmail));
        }

        foreach (var chunk in plan.Deletes.Chunk(batch))
        {
            var victims = chunk.Select(d => d.Existing).ToList();
            await target.DeleteAsync(victims, ct).ConfigureAwait(false);
            state.RemoveLinksByResourceName(victims.Select(v => v.ResourceName));
            log.LogInformation("Deleted {Count} contacts from Gmail", victims.Count);
        }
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
