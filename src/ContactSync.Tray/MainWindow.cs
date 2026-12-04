using System.Globalization;
using System.Text.Json;
using ContactSync.Core.Engine;
using ContactSync.Core.Infrastructure;
using ContactSync.Hosting;

namespace ContactSync.Tray;

/// <summary>
/// The window behind the tray icon. Status and Accounts are for him; Settings has the few
/// knobs worth having; Advanced is for whoever set it up (app registrations, healthcheck, reset).
/// Closing it just hides it.
/// </summary>
internal sealed class MainWindow : Form
{
    public const string StatusTab = "status", AccountsTab = "accounts", SettingsTab = "settings", AdvancedTab = "advanced";

    private readonly TrayApp _app;
    private readonly TabControl _tabs = new() { Dock = DockStyle.Fill };
    private bool _exiting;

    // Status
    private readonly Label _headline = new WrapLabel();
    private readonly Label _detail = new WrapLabel();
    private readonly Label _lastSuccess = new() { AutoSize = true };
    private readonly Label _nextRun = new() { AutoSize = true };
    private readonly Label _linkCount = new() { AutoSize = true };
    private readonly Button _syncNow = new() { Text = "Sync now", AutoSize = true };
    private readonly Button _fix = new() { AutoSize = true, Visible = false };
    private readonly Button _duplicates = new() { Text = "Find duplicates…", AutoSize = true };
    private readonly ListView _runs = new() { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = true };

    // Accounts
    private readonly Label _msStatus = new WrapLabel { Text = "…" };
    private readonly Label _googleStatus = new WrapLabel { Text = "…" };
    private readonly Label _firstSyncStatus = new WrapLabel();
    private readonly Button _msConnect = new() { AutoSize = true };
    private readonly Button _googleConnect = new() { AutoSize = true };
    private CancellationTokenSource? _accountCheck;

    // Settings
    private readonly NumericUpDown _interval = new() { Minimum = 5, Maximum = 1440, Increment = 5, Width = 70 };
    private readonly CheckBox _autostart = new() { Text = "Start ContactSync when I sign in to Windows", AutoSize = true };
    private readonly CheckBox _autoUpdate = new() { Text = "Install updates automatically", AutoSize = true };
    private readonly Label _settingsSaved = new() { AutoSize = true, ForeColor = Color.SeaGreen };
    private readonly Label _syncMode = new WrapLabel();
    private readonly Button _changeSyncMode = new() { Text = "Change how to sync…", AutoSize = true };
    private readonly Label _updateStatus = new WrapLabel();
    private readonly Button _checkUpdates = new() { Text = "Check for updates now", AutoSize = true };
    private bool _loadingSettings;

    // Advanced
    private readonly TextBox _msTenant = new() { Width = 320 };
    private readonly TextBox _msClient = new() { Width = 320 };
    private readonly TextBox _googleClient = new() { Width = 320 };
    private readonly TextBox _googleSecret = new() { Width = 320, UseSystemPasswordChar = true };
    private readonly TextBox _healthcheck = new() { Width = 320 };
    private readonly ComboBox _logLevel = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 140 };

    public MainWindow(TrayApp app)
    {
        _app = app;
        Text = "ContactSync" + (app.IsTestMode ? " (TEST MODE)" : "");
        Icon = TrayIcons.App;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(760, 600);
        MinimumSize = new Size(620, 480);

        _tabs.TabPages.Add(BuildStatusTab());
        _tabs.TabPages.Add(BuildAccountsTab());
        _tabs.TabPages.Add(BuildSettingsTab());
        _tabs.TabPages.Add(BuildAdvancedTab());
        _tabs.SelectedIndexChanged += (_, _) => OnTabShown();
        Controls.Add(_tabs);

        var footer = new Label
        {
            Dock = DockStyle.Bottom,
            AutoSize = false,
            Height = 22,
            TextAlign = ContentAlignment.MiddleLeft,
            ForeColor = SystemColors.GrayText,
            Padding = new Padding(8, 0, 0, 0),
            Text = $"ContactSync {Dialogs.Version}" + (app.IsTestMode ? $"   ·   TEST MODE: contacts come from {app.Host.TestSourceFile}" : ""),
        };
        Controls.Add(footer);

        Activated += (_, _) => UiOwner.Handle = Handle;
        RefreshSettings();
        LoadAdvanced();
        ShowStatus(app.Sync.Status);
    }

    public void ShowAndActivate(string? tab)
    {
        if (tab is not null)
            _tabs.SelectedTab = _tabs.TabPages.Cast<TabPage>().First(p => (string)p.Tag! == tab);
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        Activate();
        BringToFront();
        OnTabShown();
    }

    public void CloseForExit()
    {
        _exiting = true;
        Close();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_exiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            return;
        }
        _accountCheck?.Cancel();
        base.OnFormClosing(e);
    }

    private void OnTabShown()
    {
        switch ((string?)_tabs.SelectedTab?.Tag)
        {
            case StatusTab: RefreshRuns(); break;
            case AccountsTab: RefreshAccounts(); break;
            case SettingsTab: RefreshSettings(); break;
        }
    }

    // ---- Status tab -----------------------------------------------------------------------------

    private TabPage BuildStatusTab()
    {
        var page = Page("Status", StatusTab);
        var layout = Column(page);

        _headline.Font = new Font(Font.FontFamily, 13f, FontStyle.Bold);
        layout.Controls.Add(_headline);
        layout.Controls.Add(_detail);

        var facts = new TableLayoutPanel { AutoSize = true, ColumnCount = 2, Margin = new Padding(3, 6, 3, 6) };
        AddFact(facts, "Last successful sync:", _lastSuccess);
        AddFact(facts, "Next sync:", _nextRun);
        AddFact(facts, "Contacts kept in sync:", _linkCount);
        layout.Controls.Add(facts);

        _syncNow.Click += async (_, _) => await _app.SyncNowAsync();
        _fix.Click += async (_, _) => await _app.FixAsync(_app.Sync.Status.Attention);
        var preview = new Button { Text = "Preview changes…", AutoSize = true };
        preview.Click += async (_, _) => await _app.ReviewAsync(this);
        _duplicates.Click += async (_, _) => await _app.ReviewDuplicatesAsync(this);
        layout.Controls.Add(Buttons(_fix, _syncNow, preview, _duplicates));

        layout.Controls.Add(new Label { Text = "Recent activity", AutoSize = true, Font = new Font(Font, FontStyle.Bold), Margin = new Padding(3, 10, 3, 3) });
        _runs.Columns.Add("When", 130);
        _runs.Columns.Add("Type", 70);
        _runs.Columns.Add("Result", 150);
        _runs.Columns.Add("Details", 360);
        MakeCopyable(_runs);
        while (layout.RowStyles.Count < layout.Controls.Count) layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); // the activity list takes the spare height
        layout.Controls.Add(_runs);

        var logs = new Button { Text = "Open log folder", AutoSize = true };
        logs.Click += (_, _) => Dialogs.Open(_app.Host.Paths.LogsDir);
        var reports = new Button { Text = "Open reports folder", AutoSize = true };
        reports.Click += (_, _) => Dialogs.Open(_app.Host.Paths.ReportsDir);
        var diag = new Button { Text = "Export diagnostics…", AutoSize = true };
        diag.Click += (_, _) => _app.ExportDiagnostics(this);
        layout.Controls.Add(Buttons(diag, logs, reports));
        return page;
    }

    public void ShowStatus(SyncStatus status)
    {
        _headline.Text = status.Headline;
        _headline.ForeColor = status.Level switch
        {
            StatusLevel.Error => Color.Firebrick,
            StatusLevel.Attention => Color.DarkGoldenrod,
            _ => SystemColors.ControlText,
        };
        _detail.Text = status.Detail ?? "";
        _lastSuccess.Text = status.LastSuccessUtc is { } ls ? SyncCoordinator.Friendly(ls) : "never";
        _nextRun.Text = status.IsRunning ? "running now"
            : status.PausedUntilUtc is { } p ? $"paused until {SyncCoordinator.Friendly(p)}"
            : status.NextRunUtc is { } n ? (n <= DateTimeOffset.UtcNow ? "any moment" : SyncCoordinator.Friendly(n))
            : "waiting for you (see above)";
        _syncNow.Enabled = !status.IsRunning;
        _syncNow.Text = status.IsRunning ? "Syncing…" : "Sync now";
        _fix.Visible = status.Attention != Attention.None;
        _fix.Text = status.Attention switch
        {
            Attention.ReconnectMicrosoft => "Reconnect Microsoft 365…",
            Attention.ReconnectGoogle => "Reconnect Google…",
            Attention.ApproveFirstSync => "Review and approve…",
            Attention.Held => "Review held changes…",
            Attention.NotConfigured => "Finish setup…",
            Attention.WrongAccount => "Check accounts…",
            _ => "Details…",
        };
        var duplicates = TrayApp.DuplicateCount(status);
        _duplicates.Text = duplicates > 0 ? $"Review {duplicates} possible duplicate{(duplicates == 1 ? "" : "s")}…" : "Find duplicates…";
        _duplicates.Enabled = !status.IsRunning;
        if (!status.IsRunning && Visible) RefreshRuns();
    }

    /// <summary>Ctrl+C / right-click Copy copies the selected rows as tab-separated text; Ctrl+A selects all.</summary>
    private static void MakeCopyable(ListView list)
    {
        void Copy(IEnumerable<ListViewItem> rows)
        {
            var text = string.Join(Environment.NewLine, rows.Select(r =>
                string.Join('\t', r.SubItems.Cast<ListViewItem.ListViewSubItem>().Select(s => s.Text))));
            if (text.Length > 0) Clipboard.SetText(text);
        }

        list.KeyDown += (_, e) =>
        {
            if (e.Control && e.KeyCode == Keys.C) { Copy(list.SelectedItems.Cast<ListViewItem>()); e.Handled = true; }
            else if (e.Control && e.KeyCode == Keys.A) { foreach (ListViewItem i in list.Items) i.Selected = true; e.Handled = true; }
        };

        var copy = new ToolStripMenuItem("Copy", null, (_, _) => Copy(list.SelectedItems.Cast<ListViewItem>())) { ShortcutKeyDisplayString = "Ctrl+C" };
        var copyAll = new ToolStripMenuItem("Copy all", null, (_, _) => Copy(list.Items.Cast<ListViewItem>()));
        var menu = new ContextMenuStrip();
        menu.Items.AddRange([copy, copyAll]);
        menu.Opening += (_, _) => copy.Enabled = list.SelectedItems.Count > 0;
        list.ContextMenuStrip = menu;
    }

    private void RefreshRuns()
    {
        var state = _app.Host.State;
        _linkCount.Text = state.GetLinks().Count.ToString(CultureInfo.CurrentCulture);
        _runs.BeginUpdate();
        _runs.Items.Clear();
        foreach (var r in state.GetRecentRuns(100))
        {
            var mode = r.Mode == nameof(SyncMode.DryRun) ? "Preview" : "Sync";
            var outcome = r.Outcome switch
            {
                null => "running…",
                nameof(SyncOutcome.Applied) => "Changes copied",
                nameof(SyncOutcome.NoChanges) => "Up to date",
                nameof(SyncOutcome.DryRun) => "Preview only",
                nameof(SyncOutcome.Held) => "Held for safety",
                nameof(SyncOutcome.NeedsFirstSyncApproval) => "Waiting for approval",
                _ => r.Outcome,
            };
            var item = new ListViewItem([r.StartedUtc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture), mode, outcome, r.Summary ?? ""]);
            if (r.Outcome == "Failed") item.ForeColor = Color.Firebrick;
            _runs.Items.Add(item);
        }
        _runs.EndUpdate();
    }

    // ---- Accounts tab ---------------------------------------------------------------------------

    private TabPage BuildAccountsTab()
    {
        var page = Page("Accounts", AccountsTab);
        var layout = Column(page);

        layout.Controls.Add(new WrapLabel
        {
            Text = "ContactSync copies contacts one way: from Outlook to Gmail, so they show up on your phone. " +
                   "Edit contacts in Outlook. Changes made on the phone to contacts that came from Outlook get replaced by the Outlook version. " +
                   "Contacts that only exist in Gmail are never changed.",
        });

        _msConnect.Click += async (_, _) => { if (await _app.Accounts.ConnectAsync(this, AccountKind.Microsoft)) RefreshAccounts(); };
        var msSignOut = new Button { Text = "Sign out", AutoSize = true };
        msSignOut.Click += async (_, _) => { await _app.Accounts.SignOutAsync(this, AccountKind.Microsoft); RefreshAccounts(); };
        layout.Controls.Add(Group("Microsoft 365 – where your contacts come from (Outlook)", _msStatus, Buttons(_msConnect, msSignOut)));

        _googleConnect.Click += async (_, _) => { if (await _app.Accounts.ConnectAsync(this, AccountKind.Google)) RefreshAccounts(); };
        var googleSignOut = new Button { Text = "Sign out", AutoSize = true };
        googleSignOut.Click += async (_, _) => { await _app.Accounts.SignOutAsync(this, AccountKind.Google); RefreshAccounts(); };
        layout.Controls.Add(Group("Google – where contacts are copied to (your phone)", _googleStatus, Buttons(_googleConnect, googleSignOut)));

        var review = new Button { Text = "Preview and approve…", AutoSize = true };
        review.Click += async (_, _) => { await _app.ReviewAsync(this); RefreshAccounts(); };
        layout.Controls.Add(Group("First sync", _firstSyncStatus, Buttons(review)));
        return page;
    }

    public async void RefreshAccounts()
    {
        _accountCheck?.Cancel();
        var cts = _accountCheck = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var state = _app.Host.State;

        var outlookName = state.GetValue(StateKeys.MicrosoftAccountName) ?? "Outlook";
        var gmailName = state.GetValue(StateKeys.GoogleAccountName) ?? "Gmail";
        _firstSyncStatus.Text = SyncEngine.IsApproved(state, _app.Host.Settings.Sync)
            ? _app.Host.Settings.Sync.Direction switch
            {
                SyncDirection.GmailToOutlook => $"Done. Syncing {gmailName} → {outlookName}.",
                SyncDirection.TwoWay => $"Done. Syncing {outlookName} ⇄ {gmailName}.",
                _ => $"Done. Syncing {outlookName} → {gmailName}.",
            }
            : state.GetValue(StateKeys.FirstSyncApproved) == "true"
                ? "Sync settings changed. Preview what the new settings will do and approve it."
                : "Not done yet. Connect both accounts, then preview what will be copied and approve it.";

        _msStatus.Text = _googleStatus.Text = "Checking…";
        _msConnect.Text = _googleConnect.Text = "Connect…";
        try
        {
            var ms = _app.Accounts.CheckAsync(AccountKind.Microsoft, cts.Token);
            var google = _app.Accounts.CheckAsync(AccountKind.Google, cts.Token);
            Show(_msStatus, _msConnect, await ms, state.GetValue(StateKeys.MicrosoftAccountName));
            Show(_googleStatus, _googleConnect, await google, state.GetValue(StateKeys.GoogleAccountName));
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // superseded by a newer refresh, or the window closed
        }

        static void Show(Label label, Button button, (Core.Model.AccountInfo? Account, string? Problem) check, string? boundName)
        {
            if (check.Account is { } a)
            {
                label.Text = $"✔  Connected as {a.DisplayName}" +
                             (boundName is not null && !string.Equals(boundName, a.DisplayName, StringComparison.OrdinalIgnoreCase)
                                 ? $"\n⚠  ContactSync is set up to sync with {boundName}." : "");
                label.ForeColor = SystemColors.ControlText;
                button.Text = "Switch account…";
            }
            else
            {
                label.Text = "✖  " + check.Problem;
                label.ForeColor = Color.Firebrick;
                button.Text = boundName is null ? "Connect…" : "Reconnect…";
            }
        }
    }

    // ---- Settings tab ---------------------------------------------------------------------------

    private TabPage BuildSettingsTab()
    {
        var page = Page("Settings", SettingsTab);
        var layout = Column(page);

        layout.Controls.Add(Group("How to sync", _syncMode, Buttons(_changeSyncMode)));
        _changeSyncMode.Click += async (_, _) =>
        {
            _changeSyncMode.Enabled = false;
            try { await _app.ChangeSyncModeAsync(this); }
            finally
            {
                _changeSyncMode.Enabled = true;
                RefreshSettings();
                RefreshAccounts();
            }
        };

        var intervalRow = new FlowLayoutPanel { AutoSize = true, WrapContents = false };
        intervalRow.Controls.Add(new Label { Text = "Sync every", AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 6, 3, 3) });
        intervalRow.Controls.Add(_interval);
        intervalRow.Controls.Add(new Label { Text = "minutes", AutoSize = true, Margin = new Padding(3, 6, 3, 3) });
        layout.Controls.Add(intervalRow);
        layout.Controls.Add(_autostart);
        layout.Controls.Add(_autoUpdate);
        layout.Controls.Add(new WrapLabel
        {
            Text = "When automatic updates are on, new versions download in the background and install themselves " +
                   "(a restart of a few seconds) while you're away from the computer, or the next time ContactSync starts. " +
                   "Turn it off to stay on this version.",
            ForeColor = SystemColors.GrayText,
        });
        _updateStatus.Margin = new Padding(3, 10, 3, 3);
        layout.Controls.Add(_updateStatus);
        layout.Controls.Add(_checkUpdates);
        layout.Controls.Add(_settingsSaved);
        _checkUpdates.Click += async (_, _) => await CheckForUpdatesAsync();

        _interval.ValueChanged += (_, _) => SaveSettings(s => s.SyncIntervalMinutes = (int)_interval.Value);
        _autoUpdate.CheckedChanged += (_, _) => { if (!_loadingSettings) _app.SetAutoUpdate(_autoUpdate.Checked); Saved(); };
        _autostart.CheckedChanged += (_, _) =>
        {
            if (_loadingSettings) return;
            try { Autostart.Set(_autostart.Checked); Saved(); }
            catch (Exception ex) { Dialogs.Error(this, "Couldn't change the startup setting.", ex); }
        };
        return page;
    }

    public void ShowUpdateStatus()
    {
        var u = _app.Updater;
        _checkUpdates.Enabled = u.CanUpdate;
        var lines = new List<string> { $"You have version {u.CurrentVersion}." };
        if (u.UnavailableReason is { } why) lines.Add(why);
        else if (u.Pending is { } p) lines.Add($"Version {p.Version} is downloaded and installs when you're away from the computer, or choose \"Restart to install\" in the tray menu.");
        else if (u.LastError is { } err) lines.Add($"The last update check didn't work: {err}");
        else if (u.LastChecked is { } at) lines.Add($"It's the latest version (checked {at:t}).");
        _updateStatus.Text = string.Join(" ", lines);
    }

    private async Task CheckForUpdatesAsync()
    {
        var u = _app.Updater;
        Velopack.UpdateInfo? info;
        try
        {
            info = await BusyDialog.RunAsync(this, "Checking for updates…", ct => u.CheckAsync(ct), TimeSpan.FromMinutes(2));
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            Dialogs.Error(this, "Couldn't check for updates. Check the internet connection and try again.", ex);
            return;
        }
        finally
        {
            ShowUpdateStatus();
        }

        if (info is null)
        {
            Dialogs.Info(this, $"You have the latest version ({u.CurrentVersion}).");
            return;
        }
        var version = info.TargetFullRelease.Version;
        if (!Dialogs.Confirm(this, $"Version {version} is available (you have {u.CurrentVersion}).\n\n" +
                                   "Install it now? ContactSync closes and starts again by itself, which takes a few seconds."))
            return;
        try
        {
            await BusyDialog.RunAsync(this, $"Downloading version {version}…", async ct => { await u.DownloadAsync(info, null, ct); return true; }, TimeSpan.FromMinutes(30));
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            Dialogs.Error(this, "Couldn't download the update. ContactSync keeps running the current version.", ex);
            return;
        }
        u.InstallAndRestart(background: false);
    }

    public void RefreshSettings()
    {
        _loadingSettings = true;
        try
        {
            var s = _app.Host.Settings;
            _interval.Value = Math.Clamp(s.SyncIntervalMinutes, (int)_interval.Minimum, (int)_interval.Maximum);
            _autoUpdate.Checked = s.AutoUpdateEnabled;
            _syncMode.Text = DescribeSync(s.Sync) + (SyncEngine.IsApproved(_app.Host.State, s.Sync) || _app.Host.State.GetValue(StateKeys.FirstSyncApproved) != "true"
                ? ""
                : "\nWaiting for you to preview and approve the first sync with these settings (Status tab → Review).");
            try { _autostart.Checked = Autostart.IsEnabled; } catch { _autostart.Enabled = false; }
            ShowUpdateStatus();
        }
        finally
        {
            _loadingSettings = false;
        }
    }

    private void SaveSettings(Action<AppSettings> change)
    {
        if (_loadingSettings) return;
        change(_app.Host.Settings);
        _app.Host.Settings.Save(_app.Host.Paths.SettingsFile);
        Saved();
    }

    private void Saved()
    {
        if (_loadingSettings) return;
        _settingsSaved.Text = "✔ Saved";
    }

    private static string DescribeSync(SyncSettings s)
    {
        var outlookScope = s.OutlookScope.Mode == ScopeMode.All ? "all Outlook contacts"
            : "Outlook contacts in " + string.Join(" or ", new[]
              {
                  s.OutlookScope.Folders.Count > 0 ? (s.OutlookScope.Folders.Count == 1 ? "the folder " : "the folders ") + string.Join(", ", s.OutlookScope.Folders.Select(f => f.Length == 0 ? "Contacts" : f)) : null,
                  s.OutlookScope.Categories.Count > 0 ? (s.OutlookScope.Categories.Count == 1 ? "the category " : "the categories ") + string.Join(", ", s.OutlookScope.Categories) : null,
              }.OfType<string>());
        var gmailScope = s.GmailScope.FilterLabel is { } l ? $"Gmail contacts labelled \"{l}\"" : "all Gmail contacts";
        return s.Direction switch
        {
            SyncDirection.GmailToOutlook => $"Gmail → Outlook: {gmailScope} are copied to Outlook. Gmail is the master copy.",
            SyncDirection.TwoWay => $"Both ways: {outlookScope} and {gmailScope}. When the same detail changed on both sides, " + s.Conflicts switch
            {
                ConflictRule.PreferGmail => "Gmail's version wins.",
                ConflictRule.NewestWins => "the most recent edit wins.",
                _ => "Outlook's version wins.",
            },
            _ => $"Outlook → Gmail: {outlookScope} are copied to Gmail. Outlook is the master copy and is never changed.",
        };
    }

    // ---- Advanced tab ---------------------------------------------------------------------------

    private TabPage BuildAdvancedTab()
    {
        var page = Page("Advanced", AdvancedTab);
        var layout = Column(page);

        layout.Controls.Add(new WrapLabel
        {
            Text = "Set up once by whoever installed ContactSync. Changing the app registrations signs you out and needs both accounts reconnected.",
            ForeColor = Color.DarkGoldenrod,
        });

        var grid = new TableLayoutPanel { AutoSize = true, ColumnCount = 2 };
        AddFact(grid, "Microsoft tenant ID:", _msTenant);
        AddFact(grid, "Microsoft client ID:", _msClient);
        AddFact(grid, "Google client ID:", _googleClient);
        AddFact(grid, "Google client secret:", _googleSecret);
        AddFact(grid, "Healthcheck URL:", _healthcheck);
        _logLevel.Items.AddRange(["Information", "Debug"]);
        AddFact(grid, "Log detail:", _logLevel);
        layout.Controls.Add(grid);

        var import = new Button { Text = "Import Google client file…", AutoSize = true };
        import.Click += (_, _) => ImportGoogleClientFile();
        var save = new Button { Text = "Save", AutoSize = true };
        save.Click += (_, _) => SaveAdvanced();
        layout.Controls.Add(Buttons(save, import));

        var dataFolder = new Button { Text = "Open data folder", AutoSize = true };
        dataFolder.Click += (_, _) => Dialogs.Open(_app.Host.Paths.Root);
        var backup = new Button { Text = "Back up Gmail contacts now", AutoSize = true };
        backup.Click += async (_, _) => await BackupNowAsync();
        var reset = new Button { Text = "Reset account binding…", AutoSize = true };
        reset.Click += (_, _) => ResetBinding();
        var forget = new Button { Text = "Forget duplicate choices…", AutoSize = true };
        forget.Click += (_, _) => ForgetDuplicateChoices();
        layout.Controls.Add(Group("Maintenance", new WrapLabel
        {
            Text = "Backups of the Gmail contacts are saved automatically before the first sync, weekly, before merging duplicates, and before large removals. " +
                   "Resetting the binding lets ContactSync sync different accounts; the first sync must be approved again.",
        }, Buttons(dataFolder, backup, reset, forget)));
        return page;
    }

    private void LoadAdvanced()
    {
        var s = _app.Host.Settings;
        _msTenant.Text = s.Microsoft.TenantId ?? "";
        _msClient.Text = s.Microsoft.ClientId ?? "";
        _googleClient.Text = s.Google.ClientId ?? "";
        _googleSecret.Text = s.Google.ClientSecret ?? "";
        _healthcheck.Text = s.HealthcheckUrl ?? "";
        _logLevel.SelectedItem = string.Equals(s.LogLevel, "Debug", StringComparison.OrdinalIgnoreCase) ? "Debug" : "Information";
    }

    private void SaveAdvanced()
    {
        static string? Clean(string s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
        var healthcheck = Clean(_healthcheck.Text);
        if (healthcheck is not null && !(Uri.TryCreate(healthcheck, UriKind.Absolute, out var u) && u.Scheme is "https" or "http"))
        {
            Dialogs.Error(this, "The healthcheck URL should look like https://hc-ping.com/…");
            return;
        }

        var s = _app.Host.Settings;
        s.Microsoft.TenantId = Clean(_msTenant.Text);
        s.Microsoft.ClientId = Clean(_msClient.Text);
        s.Google.ClientId = Clean(_googleClient.Text);
        s.Google.ClientSecret = Clean(_googleSecret.Text);
        s.HealthcheckUrl = healthcheck;
        var logLevelChanged = !string.Equals(s.LogLevel, (string?)_logLevel.SelectedItem, StringComparison.OrdinalIgnoreCase);
        s.LogLevel = (string?)_logLevel.SelectedItem ?? "Information";
        _app.Host.SaveSettings();
        _app.Sync.UserResolved("advanced settings saved");
        Dialogs.Info(this, "Saved." + (logLevelChanged ? "\n\nThe log detail change applies after ContactSync restarts." : ""));
    }

    private void ImportGoogleClientFile()
    {
        using var dialog = new OpenFileDialog { Filter = "Google client file (*.json)|*.json", Title = "Choose the client_secret_….json downloaded from Google Cloud" };
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(dialog.FileName));
            if (!doc.RootElement.TryGetProperty("installed", out var node))
                throw new InvalidDataException("That file isn't for a \"Desktop app\" OAuth client (it has no \"installed\" section).");
            _googleClient.Text = node.GetProperty("client_id").GetString();
            _googleSecret.Text = node.GetProperty("client_secret").GetString();
            Dialogs.Info(this, "Imported. Click Save to use it.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException or KeyNotFoundException or IOException)
        {
            Dialogs.Error(this, "Couldn't read that file.", ex);
        }
    }

    private async Task BackupNowAsync()
    {
        try
        {
            var files = await BusyDialog.RunAsync(this, "Backing up Gmail contacts…",
                async ct => await (await _app.Host.EngineAsync()).BackupNowAsync(ct));
            Dialogs.Info(this, "Backup saved:\n\n" + string.Join("\n", files));
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Dialogs.Error(this, "Backup failed.", ex); }
    }

    private void ResetBinding()
    {
        if (!Dialogs.Confirm(this,
                "Reset the account binding?\n\nUse this only when ContactSync should sync a different Outlook or Gmail account. " +
                "Contacts already copied stay where they are, and you'll approve a new first sync.")) return;
        SyncEngine.UnbindAccounts(_app.Host.State);
        _app.Sync.UserResolved("account binding reset");
        RefreshAccounts();
        Dialogs.Info(this, "Done. Connect the accounts you want on the Accounts tab, then preview and approve the first sync.");
    }

    private void ForgetDuplicateChoices()
    {
        var count = _app.Host.State.GetMatchDecisions().Count;
        if (count == 0)
        {
            Dialogs.Info(this, "There are no saved duplicate choices.");
            return;
        }
        if (!Dialogs.Confirm(this,
                $"Forget {count} saved duplicate choice{(count == 1 ? "" : "s")}?\n\nPairs you marked as \"Not the same person\" will be suggested again, and merges the sync hasn't done yet are cancelled.")) return;
        _app.Host.State.ClearMatchDecisions();
        Dialogs.Info(this, "Done. Use \"Find duplicates…\" on the Status tab to review again.");
    }

    // ---- layout helpers -------------------------------------------------------------------------

    private static TabPage Page(string title, string tag) => new(title) { Tag = tag, Padding = new Padding(12), UseVisualStyleBackColor = true };

    private static TableLayoutPanel Column(Control parent)
    {
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, AutoScroll = true };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        parent.Controls.Add(layout);
        return layout;
    }

    private static FlowLayoutPanel Buttons(params Control[] buttons)
    {
        var row = new FlowLayoutPanel { AutoSize = true, WrapContents = true, Margin = new Padding(0, 4, 0, 4) };
        row.Controls.AddRange(buttons);
        return row;
    }

    private static GroupBox Group(string title, params Control[] content)
    {
        var box = new GroupBox { Text = title, Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(10), Margin = new Padding(3, 8, 3, 3) };
        var inner = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, AutoSize = true };
        inner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        inner.Controls.AddRange(content);
        box.Controls.Add(inner);
        return box;
    }

    private static void AddFact(TableLayoutPanel grid, string label, Control value)
    {
        grid.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 6, 12, 3) });
        value.Anchor = AnchorStyles.Left;
        grid.Controls.Add(value);
    }
}
