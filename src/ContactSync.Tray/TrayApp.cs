using System.Globalization;
using System.Net.NetworkInformation;
using ContactSync.Core.Engine;
using ContactSync.Core.Infrastructure;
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

    private MainWindow? _main;
    private Attention _notifiedAttention = Attention.None;
    private long _lastAttentionBalloonTicks;

    public AppHost Host { get; }
    public SyncCoordinator Sync { get; }
    public AccountActions Accounts { get; }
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

        // ---- menu ----
        _headlineItem = new ToolStripMenuItem { Enabled = false };
        _headlineItem.Font = new Font(_headlineItem.Font, FontStyle.Bold);
        _detailItem = new ToolStripMenuItem { Enabled = false };
        _fixItem = new ToolStripMenuItem("Fix this…", null, async (_, _) => await FixAsync(Sync.Status.Attention));
        _syncNowItem = new ToolStripMenuItem("Sync now", null, async (_, _) => await SyncNowAsync());
        var openItem = new ToolStripMenuItem("Open ContactSync…", null, (_, _) => ShowMain()) { Font = new Font(_headlineItem.Font, FontStyle.Bold) };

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

        var menu = new ContextMenuStrip();
        menu.Items.AddRange(
        [
            _headlineItem, _detailItem, _fixItem,
            new ToolStripSeparator(),
            openItem, _syncNowItem, pauseMenu, reconnectMenu,
            new ToolStripSeparator(),
            _autoUpdateItem,
            new ToolStripMenuItem("Export diagnostics…", null, (_, _) => ExportDiagnostics(null)),
            new ToolStripSeparator(),
            new ToolStripMenuItem("Exit", null, (_, _) => Exit()),
        ]);
        menu.Opening += (_, _) => ApplyStatus(Sync.Status);

        _icon = new NotifyIcon { ContextMenuStrip = menu, Icon = TrayIcons.For(StatusLevel.Ok), Text = "ContactSync", Visible = true };
        _icon.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowMain(); };
        _icon.BalloonTipClicked += async (_, _) => await FixAsync(Sync.Status.Attention);

        // ---- triggers ----
        Sync.StatusChanged += status => Post(() => ApplyStatus(status));
        SystemEvents.PowerModeChanged += OnPowerModeChanged;
        NetworkChange.NetworkAvailabilityChanged += OnNetworkAvailabilityChanged;
        _showWait = ThreadPool.RegisterWaitForSingleObject(showEvent, (_, _) => Post(() => ShowMain()), null, Timeout.Infinite, executeOnlyOnce: false);

        _timer = new System.Windows.Forms.Timer { Interval = (int)TickInterval.TotalMilliseconds };
        _timer.Tick += async (_, _) => await Sync.TickAsync(_shutdown.Token);
        _timer.Start();

        InitializeAutostart();
        ApplyStatus(Sync.Status);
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

        _main?.ShowStatus(status);
        Notify(status);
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

    private void ShowAttentionBalloon(SyncStatus status)
    {
        _notifiedAttention = status.Attention;
        _lastAttentionBalloonTicks = Environment.TickCount64;
        _icon.ShowBalloonTip(15_000, status.Headline, (status.Detail is { Length: > 0 } d ? Shorten(d, 180) + "\n" : "") + "Click here to fix it.",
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
            _icon.ShowBalloonTip(5_000, "Sync complete",
                p.HasChanges ? $"Added {p.Creates.Count}, updated {p.Updates.Count}, removed {p.Deletes.Count}." : "Everything was already up to date.",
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
            _icon.ShowBalloonTip(10_000, "Sync didn't finish", Shorten(ex.Message, 200) + "\nIt will try again automatically.", ToolTipIcon.Warning);
        }
    }

    /// <summary>Computes a fresh preview and shows it; asks for approval when the first sync or a held sync needs it.</summary>
    public async Task ReviewAsync(IWin32Window owner)
    {
        RunReport preview;
        try
        {
            preview = await BusyDialog.RunAsync(owner, "Checking what would change…\n\nReading contacts from Outlook and Gmail.",
                ct => Sync.RunAsync(new SyncRequest(SyncMode.DryRun), "preview", ct));
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (preview.Skipped)
        {
            Dialogs.Info(owner, "A sync is running right now. Try again in a moment.");
            return;
        }
        if (preview.Error is { } error)
        {
            Dialogs.Error(owner, "Couldn't work out the changes.", error);
            return;
        }

        var result = preview.Result!;
        var firstSyncApproved = Host.State.GetValue(StateKeys.FirstSyncApproved) == "true";
        var kind = result.Outcome == SyncOutcome.Held ? ReviewKind.Held
            : !firstSyncApproved ? ReviewKind.FirstSync
            : ReviewKind.Preview;

        using var form = new ReviewForm(result, kind);
        if (form.ShowDialog(owner) != DialogResult.OK) return;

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
                SyncOutcome.Applied => $"Done. Added {r.Plan.Creates.Count}, updated {r.Plan.Updates.Count}, removed {r.Plan.Deletes.Count}.\n\nFrom now on ContactSync keeps Gmail up to date on its own.",
                SyncOutcome.NoChanges => "Done. Everything was already up to date.",
                SyncOutcome.Held => "Outlook changed while you were reviewing, and the sync was held again. Please review once more.",
                _ => r.Outcome.ToString(),
            });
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
        && Host.State.GetValue(StateKeys.FirstSyncApproved) == "true";

    private void Greet(bool background)
    {
        var settings = Host.Settings;
        if (!IsSetUp)
        {
            if (background)
                _icon.ShowBalloonTip(15_000, "ContactSync isn't set up yet", "Click here to finish setup.", ToolTipIcon.Info);
            else
                ShowMain(settings.Google.IsConfigured && (settings.Microsoft.IsConfigured || IsTestMode) ? MainWindow.AccountsTab : MainWindow.AdvancedTab);
            return;
        }
        if (!background)
            _icon.ShowBalloonTip(5_000, "ContactSync is running",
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
