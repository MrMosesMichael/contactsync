using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using Velopack;
using Velopack.Sources;

namespace ContactSync.Tray;

/// <summary>
/// Automatic updates through Velopack. When the "Automatic updates" setting is on, checks the feed a couple of
/// minutes after start and then every few hours, downloads new versions in the background, and installs one
/// (a quick restart) once nobody is using the computer and no sync or window is open. A downloaded update is
/// also applied the next time ContactSync starts (see Program). "Check for updates" works even with the setting off.
/// </summary>
internal sealed class AppUpdater
{
    /// <summary>Dev/test override for the feed: a folder, URL, or GitHub repo URL.</summary>
    public const string FeedEnvironmentVariable = "CONTACTSYNC_UPDATE_FEED";

    private static readonly TimeSpan FirstCheckDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan CheckInterval = TimeSpan.FromHours(6);
    private static readonly TimeSpan RetryAfterFailure = TimeSpan.FromHours(1);
    private static readonly TimeSpan IdleBeforeInstall = TimeSpan.FromMinutes(15);

    private readonly Func<bool> _enabled;
    private readonly Func<bool> _busy;
    private readonly ILogger _log;
    private readonly UpdateManager? _manager;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTimeOffset _nextCheck = DateTimeOffset.UtcNow + FirstCheckDelay;
    private int _ticking;

    /// <param name="enabled">The "Automatic updates" setting.</param>
    /// <param name="busy">True while installing now would interrupt something (a sync, an open window).</param>
    public AppUpdater(Func<bool> enabled, Func<bool> busy, ILogger log)
    {
        _enabled = enabled;
        _busy = busy;
        _log = log;
        FeedUrl = ResolveFeed();
        if (FeedUrl is null) return;
        try
        {
            var manager = FeedUrl.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase)
                ? new UpdateManager(new GithubSource(FeedUrl, accessToken: null, prerelease: false))
                : new UpdateManager(FeedUrl);
            if (manager.IsInstalled) _manager = manager;
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Update manager couldn't start");
        }
    }

    public string? FeedUrl { get; }

    /// <summary>False when running a copied exe rather than an installed one, or when the build has no feed.</summary>
    public bool CanUpdate => _manager is not null;

    /// <summary>A downloaded version waiting to be installed.</summary>
    public VelopackAsset? Pending => _manager?.UpdatePendingRestart;

    public DateTimeOffset? LastChecked { get; private set; }
    public string? LastError { get; private set; }

    /// <summary>Raised (on any thread) when <see cref="Pending"/>, <see cref="LastChecked"/> or <see cref="LastError"/> change.</summary>
    public event Action? Changed;

    /// <summary>Raised (on any thread) right before ContactSync must exit so the updater can install.</summary>
    public event Action? ExitRequested;

    /// <summary>Why updates aren't available, for the settings page; null when they are.</summary>
    public string? UnavailableReason =>
        CanUpdate ? null
        : FeedUrl is null ? "This copy of ContactSync was built without an update source."
        : "Updates work once ContactSync is installed with its Setup program. This copy was started from somewhere else.";

    /// <summary>Called every few seconds by the tray timer.</summary>
    public async Task TickAsync(CancellationToken ct)
    {
        if (_manager is null || !_enabled()) return;
        if (Pending is not null)
        {
            if (!_busy() && UserIdleFor() >= IdleBeforeInstall)
            {
                _log.LogInformation("Installing update {Version} while the computer is idle", Pending.Version);
                InstallAndRestart(background: true);
            }
            return;
        }
        if (DateTimeOffset.UtcNow < _nextCheck) return;
        if (Interlocked.Exchange(ref _ticking, 1) == 1) return;

        try
        {
            var info = await CheckAsync(ct).ConfigureAwait(false);
            if (info is not null) await DownloadAsync(info, null, ct).ConfigureAwait(false);
            _nextCheck = DateTimeOffset.UtcNow + CheckInterval;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception)
        {
            // Offline, GitHub down, rate-limited…: try again later. CheckAsync/DownloadAsync logged it.
            _nextCheck = DateTimeOffset.UtcNow + RetryAfterFailure;
        }
        finally
        {
            Volatile.Write(ref _ticking, 0);
        }
    }

    /// <summary>The newer version on the feed, or null if this is the latest.</summary>
    public async Task<UpdateInfo?> CheckAsync(CancellationToken ct)
    {
        var manager = _manager ?? throw new InvalidOperationException(UnavailableReason);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var info = await manager.CheckForUpdatesAsync().WaitAsync(ct).ConfigureAwait(false);
            LastChecked = DateTimeOffset.Now;
            LastError = null;
            if (info is null) _log.LogInformation("Update check: {Version} is the latest", manager.CurrentVersion);
            else _log.LogInformation("Update check: {Version} is available (running {Current})", info.TargetFullRelease.Version, manager.CurrentVersion);
            return info;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastError = ex.Message;
            _log.LogWarning("Update check failed: {Error}", ex.Message);
            throw;
        }
        finally
        {
            _gate.Release();
            Changed?.Invoke();
        }
    }

    public async Task DownloadAsync(UpdateInfo info, Action<int>? progress, CancellationToken ct)
    {
        var manager = _manager ?? throw new InvalidOperationException(UnavailableReason);
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await manager.DownloadUpdatesAsync(info, progress, ct).ConfigureAwait(false);
            LastError = null;
            _log.LogInformation("Downloaded update {Version}", info.TargetFullRelease.Version);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LastError = ex.Message;
            _log.LogWarning("Update download failed: {Error}", ex.Message);
            throw;
        }
        finally
        {
            _gate.Release();
            Changed?.Invoke();
        }
    }

    /// <summary>Hands the downloaded update to Velopack's updater, which waits for ContactSync to exit,
    /// installs it, and starts ContactSync again. Then asks the app to exit.</summary>
    public void InstallAndRestart(bool background)
    {
        if (_manager is null || Pending is not { } asset) return;
        _manager.WaitExitThenApplyUpdates(asset, silent: true, restart: true, restartArgs: background ? ["--background"] : []);
        ExitRequested?.Invoke();
    }

    public string CurrentVersion => _manager?.CurrentVersion?.ToString() ?? Dialogs.Version;

    private static string? ResolveFeed()
    {
        var feed = Environment.GetEnvironmentVariable(FeedEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(feed))
            feed = typeof(AppUpdater).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => a.Key == "UpdateFeedUrl")?.Value;
        return string.IsNullOrWhiteSpace(feed) ? null : feed.Trim();
    }

    // ---- user idle time -------------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint Size;
        public uint Time;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    /// <summary>How long since the last keyboard or mouse input (zero if unknown, so we never install mid-use).</summary>
    private static TimeSpan UserIdleFor()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info)) return TimeSpan.Zero;
        var idleMs = unchecked((uint)Environment.TickCount - info.Time);
        return TimeSpan.FromMilliseconds(idleMs);
    }
}
