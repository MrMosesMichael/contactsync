using System.Globalization;
using System.Net.NetworkInformation;
using ContactSync.Core.Engine;
using ContactSync.Core.Infrastructure;
using ContactSync.Core.Matching;
using ContactSync.Core.Model;
using ContactSync.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Win32;

namespace ContactSync.Tray;

/// <summary>
/// The tray icon and everything hanging off it. Owns the scheduler and turns its status into the icon,
/// tooltip, menu and notifications. All UI work happens on the UI thread; status changes from background
/// syncs are marshalled through a hidden window.
/// </summary>
internal sealed class TrayApp : ApplicationContext
{
    private const string AutostartInitializedKey = "tray.autostartInitialized";
    private static readonly TimeSpan TickInterval = TimeSpan.FromSeconds(30);

    private readonly ILogger _log;
    private readonly Form _invoker;
    private readonly NotifyIcon _icon;
    private readonly System.Windows.Forms.Timer _timer;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly RegisteredWaitHandle _showWait;

    private readonly ToolStripMenuItem _headlineItem;
    private readonly ToolStripMenuItem _detailItem;
    private readonly ToolStripMenuItem _fixItem;
    private readonly ToolStripMenuItem _syncNowItem;
    private readonly ToolStripMenuItem _resumeItem;
    private readonly ToolStripMenuItem _autoUpdateItem;
    private readonly ToolStripMenuItem _duplicatesItem;
    private readonly ToolStripMenuItem _installUpdateItem;

    private MainWindow? _main;
    private Attention _notifiedAttention = Attention.None;
    private int _notifiedDuplicates;
    private bool _balloonIsAboutDuplicates;
    private long _lastAttentionBalloonTicks;

    public AppHost Host { get; }
    public SyncCoordinator Sync { get; }
    public AccountActions Accounts { get; }
    public AppUpdater Updater { get; }
    public bool IsTestMode => Host.TestSourceFile is not null;

    public TrayApp(AppHost host, EventWaitHandle showEvent, bool background)
    {
        Host = host;
        _log = host.Loggers.CreateLogger("Tray");

        // Hidden window: gives us a UI-thread handle for BeginInvoke and a default owner for sign-in prompts.
        _invoker = new Form { ShowInTaskbar = false, Text = "ContactSync" };
        _ = _invoker.Handle;
        UiOwner.Handle = _invoker.Handle;

        var health = new HealthcheckReporter(() => Host.Settings.HealthcheckUrl, host.Loggers.CreateLogger("Healthcheck"));
        Sync = new SyncCoordinator(host, host.State, () => Host.Settings, health, host.Loggers.CreateLogger("Scheduler"));
        Accounts = new AccountActions(host, Sync, _log);
        Updater = new AppUpdater(() => Host.Settings.AutoUpdateEnabled, IsBusy, host.Loggers.CreateLogger("Updates"));
        Updater.Changed += () => Post(() => { ApplyUpdateStatus(); _main?.ShowUpdateStatus(); });
        Updater.ExitRequested += () => Post(ExitForUpdate);

        // ---- menu ----
        _headlineItem = new ToolStripMenuItem { Enabled = false };
        _headlineItem.Font = new Font(_headlineItem.Font, FontStyle.Bold);
        _detailItem = new ToolStripMenuItem { Enabled = false };
        _fixItem = new ToolStripMenuItem("Fix this…", null, async (_, _) => await FixAsync(Sync.Status.Attention));
        _syncNowItem = new ToolStripMenuItem("Sync now", null, async (_, _) => await SyncNowAsync());
        var openItem = new ToolStripMenuItem("Open ContactSync…", null, (_, _) => ShowMain()) { Font = new Font(_headlineItem.Font, FontStyle.Bold) };
        _duplicatesItem = new ToolStripMenuItem("Review possible duplicates…", null, async (_, _) => await ReviewDuplicatesAsync(ShowMain(MainWindow.StatusTab))) { Visible = false };

        _resumeItem = new ToolStripMenuItem("Resume now", null, (_, _) => Sync.Resume());
        var pauseMenu = new ToolStripMenuItem("Pause syncing");
        pauseMenu.DropDownItems.AddRange(
        [
            new ToolStripMenuItem("For 1 hour", null, (_, _) => Sync.Pause(TimeSpan.FromHours(1))),
            new ToolStripMenuItem("For 4 hours", null, (_, _) => Sync.Pause(TimeSpan.FromHours(4))),
            new ToolStripMenuItem("For 24 hours", null, (_, _) => Sync.Pause(TimeSpan.FromHours(24))),
            new ToolStripSeparator(),
            _resumeItem,
        ]);

        var reconnectMenu = new ToolStripMenuItem("Accounts");
        reconnectMenu.DropDownItems.AddRange(
        [
            new ToolStripMenuItem("Reconnect Microsoft 365…", null, async (_, _) => await ConnectFromTrayAsync(AccountKind.Microsoft)),
            new ToolStripMenuItem("Reconnect Google…", null, async (_, _) => await ConnectFromTrayAsync(AccountKind.Google)),
        ]);

        _autoUpdateItem = new ToolStripMenuItem("Automatic updates") { CheckOnClick = true, Checked = host.Settings.AutoUpdateEnabled };
        _autoUpdateItem.CheckedChanged += (_, _) => SetAutoUpdate(_autoUpdateItem.Checked);
        _installUpdateItem = new ToolStripMenuItem("Restart to install the update", null, (_, _) => Updater.InstallAndRestart(background: false)) { Visible = false };

        var menu = new ContextMenuStrip();
        menu.Items.AddRange(
        [
            _headlineItem, _detailItem, _fixItem,
            new ToolStripSeparator(),
            openItem, _syncNowItem, _duplicatesItem, pauseMenu, reconnectMenu,
            new ToolStripSeparator(),
            _installUpdateItem,
            _autoUpdateItem,
            new ToolStripMenuItem("Export diagnostics…", null, (_, _) => ExportDiagnostics(null)),
            new ToolStripSeparator(),
            new ToolStripMenuItem("Exit", null, (_, _) => Exit()),
        ]);
        menu.Opening += (_, _) => ApplyStatus(Sync.Status);

        _icon = new NotifyIcon { ContextMenuStrip = menu, Icon = TrayIcons.For(StatusLevel.Ok), Text = "ContactSync", Visible = true };
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowMain(); };
        _icon.BalloonTipClicked += async (_, _) =>
        {
            if (_balloonIsAboutDuplicates) await ReviewDuplicatesAsync(ShowMain(MainWindow.StatusTab));
            else await FixAsync(Sync.Status.Attention);
        };

        // ---- triggers ----
        Sync.StatusChanged += status => Post(() => ApplyStatus(status));
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        _showWait = ThreadPool.RegisterWaitForSingleObject(showEvent, (_, _) => Post(() => ShowMain()), null, Timeout.Infinite, executeOnlyOnce: false);

        _timer = new System.Windows.Forms.Timer { Interval = (int)TickInterval.TotalMilliseconds };
        _timer.Tick += async (_, _) =>
        {
            await Sync.TickAsync(_shutdown.Token);
            await Updater.TickAsync(_shutdown.Token);
        };
        _timer.Start();

        InitializeAutostart();
        ApplyStatus(Sync.Status);
        ApplyUpdateStatus();
        Greet(background);
    }

    // ---- status → icon/menu/notifications -----------------------------------------------------

    private void ApplyStatus(SyncStatus status)
    {
        _icon.Icon = TrayIcons.For(status.Level);
        var tip = (IsTestMode ? "[TEST] " : "") + "ContactSync – " + status.Headline;
        _icon.Text = tip.Length > 127 ? tip[..127] : tip;

        _headlineItem.Text = status.Headline;
        _detailItem.Text = status.Detail is { Length: > 0 } d ? Shorten(d, 70) : "";
        _detailItem.Visible = _detailItem.Text.Length > 0;
        _fixItem.Visible = status.Attention != Attention.None;
        _fixItem.Text = FixLabel(status.Attention);
        _syncNowItem.Enabled = !status.IsRunning;
        _resumeItem.Enabled = status.PausedUntilUtc is not null;

        var duplicates = DuplicateCount(status);
        _duplicatesItem.Visible = duplicates > 0;
        _duplicatesItem.Text = $"Review {duplicates} possible duplicate{(duplicates == 1 ? "" : "s")}…";

        _main?.ShowStatus(status);
        Notify(status);
        NotifyDuplicates(status, duplicates);
    }

    public static int DuplicateCount(SyncStatus status) => status.LastResult?.Duplicates.Count ?? 0;

    /// <summary>Once when new possible duplicates appear, and only when nothing more urgent is going on.</summary>
    private void NotifyDuplicates(SyncStatus status, int count)
    {
        if (status.IsRunning || status.LastResult is null) return;
        if (count > _notifiedDuplicates && status.Attention == Attention.None)
        {
            Balloon(15_000, $"{count} possible duplicate contact{(count == 1 ? "" : "s")}",
                "Some Gmail contacts look like the same people as Outlook contacts. Click here to review them, so your phone shows each person once.",
                ToolTipIcon.Info, aboutDuplicates: true);
        }
        _notifiedDuplicates = count;
    }

    /// <summary>One notification per new problem, not one per failed run.</summary>
    private void Notify(SyncStatus status)
    {
        if (status.Attention == Attention.None)
        {
            _notifiedAttention = Attention.None;
            return;
        }
        if (status.IsRunning || status.Attention == _notifiedAttention) return;
        ShowAttentionBalloon(status);
    }

    /// <summary>Shows a notification; remembers what clicking it should open.</summary>
    private void Balloon(int timeoutMs, string title, string text, ToolTipIcon icon, bool aboutDuplicates = false)
    {
        _balloonIsAboutDuplicates = aboutDuplicates;
        _icon.ShowBalloonTip(timeoutMs, title, text, icon);
    }

    private void ShowAttentionBalloon(SyncStatus status)
    {
        _notifiedAttention = status.Attention;
        _lastAttentionBalloonTicks = Environment.TickCount64;
        Balloon(15_000, status.Headline, (status.Detail is { Length: > 0 } d ? Shorten(d, 180) + "\n" : "") + "Click here to fix it.",
            status.Level == StatusLevel.Error ? ToolTipIcon.Error : ToolTipIcon.Warning);
    }

    private static string FixLabel(Attention a) => a switch
    {
        Attention.ReconnectMicrosoft => "Reconnect Microsoft 365…",
        Attention.ReconnectGoogle => "Reconnect Google…",
        Attention.ApproveFirstSync => "Review and approve the first sync…",
        Attention.Held => "Review the held changes…",
        Attention.NotConfigured => "Finish setup…",
        Attention.WrongAccount => "Check accounts…",
        _ => "See what's wrong…",
    };

    private static string Shorten(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";

    // ---- actions (also used by the main window) ------------------------------------------------

    public async Task FixAsync(Attention attention)
    {
        switch (attention)
        {
            case Attention.ReconnectMicrosoft:
                await ConnectFromTrayAsync(AccountKind.Microsoft);
                break;
            case Attention.ReconnectGoogle:
                await ConnectFromTrayAsync(AccountKind.Google);
                break;
            case Attention.ApproveFirstSync or Attention.Held:
                await ReviewAsync(ShowMain(MainWindow.StatusTab));
                break;
            case Attention.NotConfigured:
                ShowMain(MainWindow.AdvancedTab);
                break;
            case Attention.WrongAccount:
                var main = ShowMain(MainWindow.AccountsTab);
                Dialogs.Info(main, (Sync.Status.Detail ?? "") + "\n\nReconnect with the right account, or confirm the switch when asked.");
                break;
            default:
                ShowMain(IsSetUp ? MainWindow.StatusTab : MainWindow.AccountsTab);
                break;
        }
    }

    private async Task ConnectFromTrayAsync(AccountKind kind)
    {
        var main = ShowMain(MainWindow.AccountsTab);
        if (await Accounts.ConnectAsync(main, kind)) main.RefreshAccounts();
    }

    /// <summary>Background sync with a notification when it's done (the icon shows progress).</summary>
    public async Task SyncNowAsync()
    {
        var report = await Sync.RunAsync(new SyncRequest(SyncMode.Apply), "manual", _shutdown.Token);
        if (report.Skipped) return;
        if (report.Result is { Outcome: SyncOutcome.Applied or SyncOutcome.NoChanges } r)
        {
            var p = r.Plan;
            Balloon(5_000, "Sync complete",
                p.HasChanges ? Describe(p) : "Everything was already up to date.",
                ToolTipIcon.Info);
        }
        else if (Sync.Status is { Attention: not Attention.None } status)
        {
            // Someone who clicked "Sync now" gets told why it didn't work, even if they were already
            // notified about this problem earlier (unless that notification went up just now for this run).
            if (Environment.TickCount64 - _lastAttentionBalloonTicks > 5_000) ShowAttentionBalloon(status);
        }
        else if (report.Error is { } ex)
        {
            // Below the alert threshold the scheduler stays quiet, but someone who clicked "Sync now" wants to know.
            Balloon(10_000, "Sync didn't finish", Shorten(ex.Message, 200) + "\nIt will try again automatically.", ToolTipIcon.Warning);
        }
    }

    /// <summary>Runs a dry run behind a busy dialog. Null (after telling the user why) if it didn't produce a result.</summary>
    private async Task<SyncResult?> PreviewAsync(IWin32Window owner)
    {
        RunReport preview;
        try
        {
            preview = await BusyDialog.RunAsync(owner, "Checking what would change…\n\nReading contacts from Outlook and Gmail.",
                ct => Sync.RunAsync(new SyncRequest(SyncMode.DryRun), "preview", ct));
        }
        catch (OperationCanceledException)
        {
            return null;
        }

        if (preview.Skipped)
        {
            Dialogs.Info(owner, "A sync is running right now. Try again in a moment.");
            return null;
        }
        if (preview.Error is { } error)
        {
            Dialogs.Error(owner, "Couldn't work out the changes.", error);
            return null;
        }
        return preview.Result!;
    }

    /// <summary>Computes a fresh preview and shows it; asks for approval when the first sync or a held sync needs it.</summary>
    public async Task ReviewAsync(IWin32Window owner)
    {
        SyncResult? result;
        ReviewKind kind;
        while (true)
        {
            result = await PreviewAsync(owner);
            if (result is null) return;

            var firstSyncApproved = SyncEngine.IsApproved(Host.State, Host.Settings.Sync);
            kind = result.Outcome == SyncOutcome.Held ? ReviewKind.Held
                : !firstSyncApproved ? ReviewKind.FirstSync
                : ReviewKind.Preview;

            using var form = new ReviewForm(result, kind);
            var answer = form.ShowDialog(owner);
            if (answer == DialogResult.Retry)
            {
                // "Review duplicates first": merges change what the sync will do, so preview again afterwards.
                await ReviewDuplicatesAsync(owner, result.Duplicates, syncAfterwards: false);
                continue;
            }
            if (answer != DialogResult.OK) return;
            break;
        }

        RunReport applied;
        try
        {
            applied = await BusyDialog.RunAsync(owner, "Copying contacts to Gmail…\n\nThis can take a few minutes the first time.",
                ct => Sync.RunAsync(new SyncRequest(SyncMode.Apply,
                    AllowLargeDeletes: kind == ReviewKind.Held,
                    ApproveFirstSync: kind == ReviewKind.FirstSync), "approved by user", ct),
                timeout: TimeSpan.FromHours(1));
        }
        catch (OperationCanceledException)
        {
            Dialogs.Info(owner, "Stopped. Anything already copied stays in Gmail; the next sync picks up where this one left off.");
            return;
        }

        if (applied.Error is { } ex) Dialogs.Error(owner, "The sync didn't finish.", ex);
        else if (applied.Result is { } r)
            Dialogs.Info(owner, r.Outcome switch
            {
                SyncOutcome.Applied => $"Done. {Describe(r.Plan)}\n\nFrom now on ContactSync keeps Gmail up to date on its own.",
                SyncOutcome.NoChanges => "Done. Everything was already up to date.",
                SyncOutcome.Held => "Outlook changed while you were reviewing, and the sync was held again. Please review once more.",
                _ => r.Outcome.ToString(),
            });
    }

    private static string Describe(Core.Planning.SyncPlan p)
    {
        var adopted = p.Updates.Count(u => u.Reason == Core.Planning.UpdateReason.Adopted);
        var merged = p.Deletes.Count(d => d.Reason == Core.Planning.DeleteReason.MergedIntoOutlook);
        var text = $"Added {p.Creates.Count}, updated {p.Updates.Count - adopted}, removed {p.Deletes.Count - merged}.";
        if (adopted + merged > 0) text += $" Merged {adopted + merged} duplicate{(adopted + merged == 1 ? "" : "s")}.";
        return text;
    }

    /// <summary>
    /// Shows the duplicate review and saves the decisions. Merges that keep the other side's details (or both) update
    /// the contacts straight away; see <see cref="DuplicateResolver"/>.
    /// With no <paramref name="candidates"/>, runs a preview to find them first.
    /// </summary>
    public async Task ReviewDuplicatesAsync(IWin32Window owner, IReadOnlyList<DuplicateCandidate>? candidates = null, bool syncAfterwards = true)
    {
        if (candidates is null)
        {
            var preview = await PreviewAsync(owner);
            if (preview is null) return;
            candidates = preview.Duplicates;
        }
        if (candidates.Count == 0)
        {
            Dialogs.Info(owner, "No possible duplicates found. Every Gmail contact either came from Outlook or doesn't look like anyone in Outlook.");
            return;
        }

        IReadOnlyList<ReviewChoice> choices;
        using (var form = new DuplicatesForm(candidates, Host.Settings.Sync))
        {
            if (form.ShowDialog(owner) != DialogResult.OK) return;
            choices = form.Choices;
        }
        if (choices.Count == 0) return;

        ResolveResult result;
        try
        {
            var writes = choices.Count(c => c.Kind.IsMerge()
                && DuplicateResolver.Plan(c.Candidate, c.Kind, Host.Settings.Sync) is { } w && (w.Outlook is not null || w.Gmail is not null));
            result = await BusyDialog.RunAsync(owner,
                writes > 0 ? $"Saving your choices…\n\nUpdating {writes} merged contact{(writes == 1 ? "" : "s")}." : "Saving your choices…",
                async ct => await DuplicateResolver.ApplyAsync(
                    writes > 0 ? await Host.SourceAsync() : null,
                    writes > 0 ? Host.Target() : null,
                    Host.State, choices, Host.Settings.Sync, _log, ct),
                timeout: TimeSpan.FromMinutes(30));
        }
        catch (OperationCanceledException)
        {
            Dialogs.Info(owner, "Stopped. The choices saved so far are kept; the rest are still waiting for review.");
            return;
        }
        catch (Exception ex)
        {
            Dialogs.Error(owner, "Couldn't save your choices. The choices saved so far are kept.", ex);
            return;
        }

        var firstSyncApproved = SyncEngine.IsApproved(Host.State, Host.Settings.Sync);
        var lines = new List<string>();
        if (result.Merged > 0)
            lines.Add($"Merged {result.Merged}" + (result.ContactsChanged > 0 ? $" ({result.ContactsChanged} contacts updated with the merged details). " : ". ") +
                      (firstSyncApproved && syncAfterwards ? "The other copies are being updated now." : "The other copies are updated when the sync runs."));
        if (result.NotDuplicates > 0)
            lines.Add($"{result.NotDuplicates} marked as different people. ContactSync won't suggest them again.");
        if (result.Failed.Count > 0)
            lines.Add($"{result.Failed.Count} couldn't be merged and are still waiting for review:\n" +
                      string.Join("\n", result.Failed.Take(5).Select(f => $"  •  {f.Candidate.Outlook.BestName}: {f.Error}")));
        if (result.Failed.Count > 0) Dialogs.Error(owner, string.Join("\n\n", lines));
        else Dialogs.Info(owner, string.Join("\n\n", lines));

        if (result.Merged > 0 && firstSyncApproved && syncAfterwards) await SyncNowAsync();
    }

    /// <summary>
    /// Lets the user choose how to sync. Reads the Outlook folders and categories and the Gmail labels first, so they
    /// can be ticked instead of typed. A change only takes effect once its first sync is previewed and approved.
    /// </summary>
    public async Task ChangeSyncModeAsync(IWin32Window owner)
    {
        IReadOnlyCollection<string> folders = [], categories = [], labels = [];
        try
        {
            (folders, categories, labels) = await BusyDialog.RunAsync(owner, "Reading your folders, categories and labels…", async ct =>
            {
                var outlook = await (await Host.SourceAsync()).ReadAllAsync(ct);
                var gmail = await Host.Target().ReadAllAsync(ct);
                return ((IReadOnlyCollection<string>)outlook.Select(c => c.FolderPath ?? "").Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                        (IReadOnlyCollection<string>)outlook.SelectMany(c => c.Categories).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
                        (IReadOnlyCollection<string>)gmail.SelectMany(g => g.Data.Categories)
                            .Where(l => !GmailLabels.Reserved.Contains(l) && !string.Equals(l, GmailLabels.Managed, StringComparison.OrdinalIgnoreCase))
                            .Distinct(StringComparer.OrdinalIgnoreCase).ToList());
            }, TimeSpan.FromMinutes(5));
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Couldn't read folders and labels for the sync settings");
            if (!Dialogs.Confirm(owner, "Couldn't read the Outlook folders and Gmail labels (" + ex.Message + ").\n\n" +
                                        "Change the sync settings anyway? You can still type a Gmail label."))
                return;
        }

        SyncSettings chosen;
        using (var form = new SyncModeForm(Host.Settings.Sync, folders, categories, labels))
        {
            if (form.ShowDialog(owner) != DialogResult.OK || form.Result is null) return;
            chosen = form.Result;
        }
        if (chosen.Signature() == Host.Settings.Sync.Signature() && chosen.Conflicts == Host.Settings.Sync.Conflicts) return;

        Host.Settings.Sync = chosen;
        Host.SaveSettings();
        _log.LogInformation("Sync settings changed: {Direction}, conflicts {Conflicts}, Outlook scope {OutlookScope}, Gmail scope {GmailScope}",
            chosen.Direction, chosen.Conflicts, chosen.OutlookScope.Mode, chosen.GmailScope.Mode);
        if (SyncEngine.IsApproved(Host.State, chosen)) return; // e.g. back to settings that were already approved
        if (!IsSetUp && Host.State.GetValue(StateKeys.FirstSyncApproved) != "true") return; // still setting up: the first sync covers it

        if (Dialogs.Confirm(owner, "Saved. Nothing syncs with the new settings until you've looked at a preview and approved it.\n\nPreview now?"))
            await ReviewAsync(owner);
    }

    public void ExportDiagnostics(IWin32Window? owner)
    {
        try
        {
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var zip = DiagnosticsExporter.Export(Host.Paths, Host.State, desktop, Sync.Status);
            _log.LogInformation("Exported diagnostics to {Zip}", zip);
            Dialogs.Info(owner, $"Saved {Path.GetFileName(zip)} to your Desktop.\n\nIt contains logs and settings (no passwords or contacts). Email it to whoever supports ContactSync.");
            Dialogs.Open(desktop);
        }
        catch (Exception ex)
        {
            Dialogs.Error(owner, "Couldn't export diagnostics.", ex);
        }
    }

    public void SetAutoUpdate(bool enabled)
    {
        if (Host.Settings.AutoUpdateEnabled == enabled) return;
        Host.Settings.AutoUpdateEnabled = enabled;
        Host.Settings.Save(Host.Paths.SettingsFile);
        _autoUpdateItem.Checked = enabled;
        _main?.RefreshSettings();
        _log.LogInformation("Automatic updates turned {State}", enabled ? "on" : "off");
    }

    private void ApplyUpdateStatus()
    {
        var pending = Updater.Pending;
        _installUpdateItem.Visible = pending is not null;
        if (pending is not null) _installUpdateItem.Text = $"Restart to install version {pending.Version}";
    }

    /// <summary>Installing now would interrupt the user: a sync is running or a ContactSync window is open.</summary>
    private bool IsBusy() =>
        Sync.Status.IsRunning || Application.OpenForms.Cast<Form>().Any(f => f.Visible && !ReferenceEquals(f, _invoker));

    /// <summary>Velopack's updater is waiting for us to exit. Let a running sync stop cleanly first (it resumes after the restart).</summary>
    private void ExitForUpdate()
    {
        _log.LogInformation("Exiting to install an update");
        ExitThread();
    }

    public MainWindow ShowMain(string? tab = null)
    {
        if (_main is null || _main.IsDisposed)
            _main = new MainWindow(this);
        _main.ShowAndActivate(tab);
        return _main;
    }

    // ---- startup / shutdown ---------------------------------------------------------------------

    private void InitializeAutostart()
    {
        try
        {
            // First run turns autostart on, so it keeps working after a reboot without anyone remembering to.
            if (Host.State.GetValue(AutostartInitializedKey) is null)
            {
                Autostart.Set(true);
                Host.State.SetValue(AutostartInitializedKey, DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                _log.LogInformation("Autostart enabled");
            }
            else
            {
                Autostart.RepairPath();
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Couldn't configure autostart");
        }
    }

    /// <summary>App registrations entered and the first sync approved.</summary>
    public bool IsSetUp =>
        (Host.Settings.Microsoft.IsConfigured || IsTestMode) && Host.Settings.Google.IsConfigured
        && SyncEngine.IsApproved(Host.State, Host.Settings.Sync);

    private void Greet(bool background)
    {
        var settings = Host.Settings;
        if (!IsSetUp)
        {
            if (background)
                Balloon(15_000, "ContactSync isn't set up yet", "Click here to finish setup.", ToolTipIcon.Info);
            else
                ShowMain(settings.Google.IsConfigured && (settings.Microsoft.IsConfigured || IsTestMode) ? MainWindow.AccountsTab : MainWindow.AdvancedTab);
            return;
        }
        if (!background)
            Balloon(5_000, "ContactSync is running",
                "It syncs in the background. Find it in the notification area by the clock.", ToolTipIcon.Info);
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume) Sync.RequestSoon("resumed from sleep");
    }

    private void OnNetworkAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs e)
    {
        if (e.IsAvailable) Sync.RequestSoon("network available");
    }

    private void Post(Action action)
    {
        if (_invoker.IsDisposed) return;
        try { _invoker.BeginInvoke(action); }
        catch (InvalidOperationException) { /* shutting down */ }
    }

    private void Exit()
    {
        if (Sync.Status.IsRunning && !Dialogs.Confirm(_main is { Visible: true } ? _main : null,
                "A sync is running. Exit anyway?\n\nNothing is lost; the next sync picks up where this one stopped."))
            return;
        _log.LogInformation("Exit requested by user");
        ExitThread();
    }

    protected override void ExitThreadCore()
    {
        _shutdown.Cancel();
        _timer.Stop();
        _icon.Visible = false;
        _main?.CloseForExit();
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            NetworkChange.NetworkAvailabilityChanged -= OnNetworkAvailabilityChanged;
            _showWait.Unregister(null);
            _timer.Dispose();
            _icon.Dispose();
            _main?.Dispose();
            _invoker.Dispose();
            _shutdown.Dispose();
        }
        base.Dispose(disposing);
    }
}
