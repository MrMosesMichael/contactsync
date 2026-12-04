using System.CommandLine;
using System.Text.Json;
using ContactSync.Hosting;
using ContactSync.Core.Engine;
using ContactSync.Core.Infrastructure;

// Exit codes, for scripting and Task Scheduler.
const int Ok = 0, Failed = 1, NeedsReconnect = 2, NeedsAttention = 3, WrongAccount = 4, NotConfigured = 5;

var verbose = new Option<bool>("--verbose", "-v") { Description = "Debug-level logging", Recursive = true };

// ---- configure -------------------------------------------------------------
var msTenant = new Option<string?>("--ms-tenant") { Description = "Microsoft Entra directory (tenant) ID" };
var msClient = new Option<string?>("--ms-client") { Description = "Microsoft Entra application (client) ID" };
var googleClientFile = new Option<FileInfo?>("--google-client-file") { Description = "client_secret_*.json downloaded from Google Cloud (Desktop app client)" };
var healthcheck = new Option<string?>("--healthcheck-url") { Description = "healthchecks.io ping URL (empty string to clear)" };
var direction = new Option<SyncDirection?>("--direction") { Description = "OutlookToGmail (default), GmailToOutlook or TwoWay" };
var conflicts = new Option<ConflictRule?>("--conflicts") { Description = "Two-way: PreferOutlook (default), PreferGmail or NewestWins" };
var gmailLabel = new Option<string?>("--gmail-label") { Description = "Only Gmail contacts with this label sync to Outlook (empty string: all contacts)" };
var outlookFolders = new Option<string?>("--outlook-folders") { Description = "Comma-separated Outlook folders to sync to Gmail (\"\" in the list: the default Contacts folder; empty string with no categories: all contacts)" };
var outlookCategories = new Option<string?>("--outlook-categories") { Description = "Comma-separated Outlook categories to sync to Gmail (a contact syncs if it's in a listed folder OR has a listed category)" };
var configure = new Command("configure", "Set account/app IDs and options in settings.json")
    { msTenant, msClient, googleClientFile, healthcheck, direction, conflicts, gmailLabel, outlookFolders, outlookCategories };
configure.SetAction(pr => RunSync(pr, host =>
{
    var s = host.Settings;
    if (pr.GetValue(msTenant) is { } t) s.Microsoft.TenantId = t.Trim();
    if (pr.GetValue(msClient) is { } c) s.Microsoft.ClientId = c.Trim();
    if (pr.GetValue(googleClientFile) is { } f)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(f.FullName));
        var node = doc.RootElement.TryGetProperty("installed", out var installed) ? installed
            : throw new NotConfiguredException("That file isn't a Desktop-app OAuth client (no \"installed\" section). Create the client with type 'Desktop app'.");
        s.Google.ClientId = node.GetProperty("client_id").GetString();
        s.Google.ClientSecret = node.GetProperty("client_secret").GetString();
    }
    if (pr.GetValue(healthcheck) is { } h) s.HealthcheckUrl = string.IsNullOrWhiteSpace(h) ? null : h.Trim();
    if (pr.GetValue(direction) is { } d) s.Sync.Direction = d;
    if (pr.GetValue(conflicts) is { } cr) s.Sync.Conflicts = cr;
    if (pr.GetValue(gmailLabel) is { } gl)
        s.Sync.GmailScope = string.IsNullOrWhiteSpace(gl) ? new GmailScope() : new GmailScope { Mode = ScopeMode.Filtered, Label = gl.Trim() };
    if (pr.GetValue(outlookFolders) is { } of) s.Sync.OutlookScope.Folders = SplitList(of);
    if (pr.GetValue(outlookCategories) is { } oc) s.Sync.OutlookScope.Categories = SplitList(oc).Where(x => x.Length > 0).ToList();
    if (pr.GetValue(outlookFolders) is not null || pr.GetValue(outlookCategories) is not null)
        s.Sync.OutlookScope.Mode = s.Sync.OutlookScope.Folders.Count + s.Sync.OutlookScope.Categories.Count > 0 ? ScopeMode.Filtered : ScopeMode.All;
    host.SaveSettings();
    Console.WriteLine($"Settings saved to {host.Paths.SettingsFile}");
    Console.WriteLine($"  Microsoft: {(s.Microsoft.IsConfigured ? "configured" : "NOT configured")}");
    Console.WriteLine($"  Google:    {(s.Google.IsConfigured ? "configured" : "NOT configured")}");
    Console.WriteLine($"  Sync:      {Describe(s.Sync)}");
    if (!SyncEngine.IsApproved(host.State, s.Sync) && host.State.GetValue(StateKeys.FirstSyncApproved) == "true")
        Console.WriteLine("  The sync settings changed: preview with `sync`, then approve with `sync --apply --approve-first-sync`.");
    return Task.FromResult(Ok);
}));

static List<string> SplitList(string value) =>
    string.IsNullOrWhiteSpace(value) ? [] : value.Split(',').Select(x => x.Trim().Trim('"')).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

static string Describe(SyncSettings s)
{
    var outlookScope = s.OutlookScope.Mode == ScopeMode.All ? "all Outlook contacts"
        : "Outlook " + string.Join(" or ", new[]
          {
              s.OutlookScope.Folders.Count > 0 ? "folders " + string.Join(", ", s.OutlookScope.Folders.Select(f => f.Length == 0 ? "(default)" : f)) : null,
              s.OutlookScope.Categories.Count > 0 ? "categories " + string.Join(", ", s.OutlookScope.Categories) : null,
          }.OfType<string>());
    var gmailScope = s.GmailScope.FilterLabel is { } l ? $"Gmail label '{l}'" : "all Gmail contacts";
    return s.Direction switch
    {
        SyncDirection.GmailToOutlook => $"Gmail → Outlook ({gmailScope})",
        SyncDirection.TwoWay => $"two-way ({outlookScope}; {gmailScope}; conflicts: {s.Conflicts})",
        _ => $"Outlook → Gmail ({outlookScope})",
    };
}

// ---- login / logout --------------------------------------------------------
var deviceCode = new Option<bool>("--device-code") { Description = "Microsoft only: sign in by entering a code at microsoft.com/devicelogin" };
var loginAccount = new Argument<string>("account") { Description = "microsoft or google" };
loginAccount.AcceptOnlyFromAmong("microsoft", "google");
var login = new Command("login", "Sign in to Microsoft 365 or Google (opens a browser)") { loginAccount, deviceCode };
login.SetAction(pr => Run(pr, async (host, ct) =>
{
    if (pr.GetValue(loginAccount) == "microsoft")
    {
        var auth = await host.MicrosoftAuthAsync();
        var result = pr.GetValue(deviceCode)
            ? await auth.SignInWithDeviceCodeAsync(Console.WriteLine, ct)
            : await auth.SignInInteractiveAsync(ct);
        Console.WriteLine($"Microsoft: signed in as {result.Account.Username}");
    }
    else
    {
        var credential = await host.GoogleAuth().SignInInteractiveAsync(ct);
        var account = await ContactSync.Google.GoogleAuth.GetAccountAsync(credential, ct);
        Console.WriteLine($"Google: signed in as {account.DisplayName}");
    }
    return Ok;
}));

var logoutAccount = new Argument<string>("account") { Description = "microsoft or google" };
logoutAccount.AcceptOnlyFromAmong("microsoft", "google");
var logout = new Command("logout", "Forget the stored sign-in for an account") { logoutAccount };
logout.SetAction(pr => Run(pr, async (host, ct) =>
{
    if (pr.GetValue(logoutAccount) == "microsoft") await (await host.MicrosoftAuthAsync()).SignOutAsync();
    else await host.GoogleAuth().SignOutAsync(ct);
    Console.WriteLine("Signed out.");
    return Ok;
}));

// ---- whoami ----------------------------------------------------------------
var whoami = new Command("whoami", "Show which accounts are signed in (no browser)");
whoami.SetAction(pr => Run(pr, async (host, ct) =>
{
    var code = Ok;
    try
    {
        var ms = await (await host.SourceAsync()).GetAccountAsync(ct);
        Console.WriteLine($"Microsoft: {ms.DisplayName}");
    }
    catch (Exception ex) when (ex is ReconnectRequiredException or NotConfiguredException)
    {
        Console.WriteLine($"Microsoft: {ex.Message}");
        code = NeedsReconnect;
    }
    try
    {
        var g = await host.Target().GetAccountAsync(ct);
        Console.WriteLine($"Google:    {g.DisplayName}");
    }
    catch (Exception ex) when (ex is ReconnectRequiredException or NotConfiguredException)
    {
        Console.WriteLine($"Google:    {ex.Message}");
        code = NeedsReconnect;
    }
    Console.WriteLine($"Bound to:  Microsoft={host.State.GetValue(StateKeys.MicrosoftAccountName) ?? "(not yet)"}, Google={host.State.GetValue(StateKeys.GoogleAccountName) ?? "(not yet)"}");
    return code;
}));

// ---- sync ------------------------------------------------------------------
var apply = new Option<bool>("--apply") { Description = "Actually write to Gmail (default is a dry run that only writes a report)" };
var approveFirst = new Option<bool>("--approve-first-sync") { Description = "Confirm you've reviewed the first-sync report" };
var allowDeletes = new Option<bool>("--allow-large-deletes") { Description = "Override the safety hold on unusually many deletions (a backup is taken first)" };
var fromFile = new Option<FileInfo?>("--from-file") { Description = "TESTING ONLY: read contacts from a JSON file instead of Outlook" };
var sync = new Command("sync", "Sync Outlook contacts to Gmail (dry run unless --apply)") { apply, approveFirst, allowDeletes, fromFile };
sync.SetAction(pr => Run(pr, async (host, ct) =>
{
    var engine = await host.EngineAsync(pr.GetValue(fromFile) is { } file ? new JsonFileContactSource(file.FullName) : null);
    var request = new SyncRequest(
        pr.GetValue(apply) ? SyncMode.Apply : SyncMode.DryRun,
        AllowLargeDeletes: pr.GetValue(allowDeletes),
        ApproveFirstSync: pr.GetValue(approveFirst));
    var result = await engine.RunAsync(request, ct);

    Console.WriteLine();
    Console.WriteLine($"Outcome: {result.Outcome} in {result.Duration.TotalSeconds:0.0}s");
    Console.WriteLine($"Plan:    {result.Plan.Summary}");
    foreach (var w in result.Plan.Warnings) Console.WriteLine($"Note:    {w}");
    foreach (var op in result.Plan.TwoWay)
        foreach (var c in op.Conflicts)
            Console.WriteLine($"Conflict: {op.Result.BestName}: {c.Field} changed on both sides; keeping {c.Winner}'s \"{c.Kept}\" over \"{c.Dropped}\"");
    if (result.ReportPath is not null) Console.WriteLine($"Report:  {result.ReportPath}");
    foreach (var b in result.BackupFiles) Console.WriteLine($"Backup:  {b}");
    if (result.Duplicates.Count > 0)
    {
        Console.WriteLine($"Possible duplicates ({result.Duplicates.Count}; review them in the ContactSync window):");
        foreach (var d in result.Duplicates)
            Console.WriteLine($"  [{d.Strength}] Outlook \"{d.Outlook.BestName}\" ~ Gmail \"{d.Gmail.Data.BestName}\": {string.Join("; ", d.Reasons)}");
    }
    if (result.Outcome == SyncOutcome.NeedsFirstSyncApproval)
        Console.WriteLine("Review the report, then run: contactsync-cli sync --apply --approve-first-sync");
    return result.Outcome is SyncOutcome.Held or SyncOutcome.NeedsFirstSyncApproval ? NeedsAttention : Ok;
}));

// ---- backup / status / unbind ----------------------------------------------
var backup = new Command("backup", "Back up all Gmail contacts now (JSON + vCard)");
backup.SetAction(pr => Run(pr, async (host, ct) =>
{
    var files = await (await host.EngineAsync()).BackupNowAsync(ct);
    foreach (var f in files) Console.WriteLine(f);
    return Ok;
}));

var status = new Command("status", "Show recent sync runs");
status.SetAction(pr => RunSync(pr, host =>
{
    Console.WriteLine($"Data folder: {host.Paths.Root}");
    Console.WriteLine($"Last success: {host.State.GetValue(StateKeys.LastSuccessUtc) ?? "never"}");
    Console.WriteLine($"Last backup:  {host.State.GetValue(StateKeys.LastBackupUtc) ?? "never"}");
    Console.WriteLine($"Synced links: {host.State.GetLinks().Count}");
    Console.WriteLine($"Sync:         {Describe(host.Settings.Sync)}{(SyncEngine.IsApproved(host.State, host.Settings.Sync) ? "" : " (not approved yet)")}");
    Console.WriteLine();
    foreach (var r in host.State.GetRecentRuns(15))
        Console.WriteLine($"#{r.Id,-5} {r.StartedUtc.ToLocalTime():yyyy-MM-dd HH:mm} {r.Mode,-7} {r.Outcome ?? "(running)",-22} {r.Summary}");
    return Task.FromResult(Ok);
}));

var inspectOutlook = new Command("inspect-outlook", "Read-only: list Outlook contact folders and counts (no Google needed)");
inspectOutlook.SetAction(pr => Run(pr, async (host, ct) =>
{
    var source = await host.SourceAsync();
    var account = await source.GetAccountAsync(ct);
    var contacts = await source.ReadAllAsync(ct);
    Console.WriteLine();
    Console.WriteLine($"Account: {account.DisplayName}");
    Console.WriteLine($"{contacts.Count} contacts in scope:");
    foreach (var g in contacts.GroupBy(c => c.FolderPath ?? "(default Contacts)").OrderBy(g => g.Key))
        Console.WriteLine($"  {g.Count(),5}  {g.Key}");
    Console.WriteLine();
    Console.WriteLine($"  with email:    {contacts.Count(c => c.Emails.Count > 0)}");
    Console.WriteLine($"  with phone:    {contacts.Count(c => c.Phones.Count > 0)}");
    Console.WriteLine($"  with birthday: {contacts.Count(c => c.Birthday is not null)}");
    Console.WriteLine($"  categories:    {string.Join(", ", contacts.SelectMany(c => c.Categories).Distinct(StringComparer.OrdinalIgnoreCase).DefaultIfEmpty("(none)"))}");
    return Ok;
}));

var yes = new Option<bool>("--yes") { Description = "Confirm" };
var unbind = new Command("unbind", "Forget which Microsoft/Google accounts this install is tied to (after a deliberate account change)") { yes };
unbind.SetAction(pr => RunSync(pr, host =>
{
    if (!pr.GetValue(yes))
    {
        Console.WriteLine("This resets account binding and first-sync approval. Re-run with --yes to confirm.");
        return Task.FromResult(NeedsAttention);
    }
    SyncEngine.UnbindAccounts(host.State);
    Console.WriteLine("Account binding cleared. The next sync will need --approve-first-sync again.");
    return Task.FromResult(Ok);
}));

var root = new RootCommand("ContactSync: Outlook (Microsoft 365) ⇄ Gmail contact sync. Admin/developer tool.")
{
    verbose, configure, login, logout, whoami, inspectOutlook, sync, backup, status, unbind,
};
return await root.Parse(args).InvokeAsync();

// ---- shared error handling --------------------------------------------------
Task<int> RunSync(ParseResult pr, Func<AppHost, Task<int>> action) => Run(pr, (h, _) => action(h));

async Task<int> Run(ParseResult pr, Func<AppHost, CancellationToken, Task<int>> action)
{
    using var host = AppHost.Create(new AppHostOptions { Verbose = pr.GetValue(verbose) });
    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
    var log = host.Loggers.CreateLogger("cli");
    try
    {
        return await action(host, cts.Token);
    }
    catch (ReconnectRequiredException ex)
    {
        Console.Error.WriteLine($"{ex.Account}: {ex.Message}  →  run: contactsync-cli login {ex.Account.ToString().ToLowerInvariant()}");
        return NeedsReconnect;
    }
    catch (AccountMismatchException ex)
    {
        Console.Error.WriteLine(ex.Message);
        Console.Error.WriteLine("If this change is intentional, run: contactsync-cli unbind --yes");
        return WrongAccount;
    }
    catch (NotConfiguredException ex)
    {
        Console.Error.WriteLine(ex.Message);
        return NotConfigured;
    }
    catch (OperationCanceledException)
    {
        Console.Error.WriteLine("Cancelled.");
        return Failed;
    }
    catch (Exception ex)
    {
        Microsoft.Extensions.Logging.LoggerExtensions.LogError(log, ex, "Command failed");
        return Failed;
    }
}
