using System.Globalization;
using ContactSync.Core.Abstractions;
using ContactSync.Core.Engine;
using ContactSync.Core.Infrastructure;
using Microsoft.Extensions.Logging;

namespace ContactSync.Hosting;

public enum StatusLevel { Ok, Syncing, Attention, Paused, Error }

/// <summary>Something only the user can resolve. Values that block automatic syncing are listed in <see cref="SyncCoordinator.Blocks"/>.</summary>
public enum Attention
{
    None,
    NotConfigured,
    ReconnectMicrosoft,
    ReconnectGoogle,
    WrongAccount,
    ApproveFirstSync,
    Held,
    SyncFailing,
}

public sealed record SyncStatus(
    StatusLevel Level,
    Attention Attention,
    string Headline,
    string? Detail,
    bool IsRunning,
    DateTimeOffset? LastSuccessUtc,
    DateTimeOffset? NextRunUtc,
    DateTimeOffset? PausedUntilUtc,
    SyncResult? LastResult);

/// <param name="Result">The sync result, when the run got that far.</param>
/// <param name="Error">What went wrong, when it didn't.</param>
/// <param name="Skipped">Nothing ran (another sync was already running, or nothing was due).</param>
public sealed record RunReport(SyncResult? Result, Exception? Error, bool Skipped)
{
    public static readonly RunReport NotRun = new(null, null, true);
}

/// <summary>
/// Decides when to sync and keeps the status the tray icon shows. Never runs two syncs at once.
/// Automatic syncs stop while something needs the user (sign-in, approval, wrong account), so a
/// problem produces one notification instead of one every half hour. Transient errors are retried with
/// backoff and only reported after <see cref="FailuresBeforeAlert"/> in a row.
/// Holds no UI code; <see cref="StatusChanged"/> fires on whatever thread made the change.
/// </summary>
public sealed class SyncCoordinator
{
    public const string PausedUntilKey = "tray.pausedUntilUtc";
    public const int FailuresBeforeAlert = 3;
    public static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan SoonDelay = TimeSpan.FromSeconds(30);

    private readonly ISyncRunner _runner;
    private readonly ISyncStateStore _state;
    private readonly Func<AppSettings> _settings;
    private readonly IHealthReporter _health;
    private readonly TimeProvider _time;
    private readonly ILogger _log;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _lock = new();

    private DateTimeOffset _nextRunUtc;
    private int _failures;
    private Attention _attention;
    private string? _attentionDetail;
    private SyncResult? _lastResult;
    private bool _running;

    public event Action<SyncStatus>? StatusChanged;

    public SyncCoordinator(ISyncRunner runner, ISyncStateStore state, Func<AppSettings> settings, IHealthReporter health, ILogger log, TimeProvider? time = null)
    {
        _runner = runner;
        _state = state;
        _settings = settings;
        _health = health;
        _log = log;
        _time = time ?? TimeProvider.System;
        _nextRunUtc = Now + StartupDelay;
    }

    private DateTimeOffset Now => _time.GetUtcNow();

    public TimeSpan Interval => TimeSpan.FromMinutes(Math.Clamp(_settings().SyncIntervalMinutes, 5, 24 * 60));

    public static bool Blocks(Attention a) =>
        a is Attention.NotConfigured or Attention.ReconnectMicrosoft or Attention.ReconnectGoogle
          or Attention.WrongAccount or Attention.ApproveFirstSync;

    public DateTimeOffset? PausedUntil =>
        DateTimeOffset.TryParse(_state.GetValue(PausedUntilKey), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var t) && t > Now
            ? t : null;

    public bool IsDue
    {
        get
        {
            lock (_lock)
                if (_running || Blocks(_attention) || Now < _nextRunUtc) return false;
            return PausedUntil is null;
        }
    }

    public void Pause(TimeSpan duration)
    {
        var until = Now + duration;
        _state.SetValue(PausedUntilKey, until.ToString("O", CultureInfo.InvariantCulture));
        _log.LogInformation("Sync paused until {Until}", until.ToLocalTime());
        Raise();
    }

    public void Resume()
    {
        _state.SetValue(PausedUntilKey, null);
        _log.LogInformation("Sync resumed");
        RequestSoon("resumed");
    }

    /// <summary>Something happened that's worth a sync shortly (wake from sleep, network back, settings changed).</summary>
    public void RequestSoon(string reason)
    {
        lock (_lock)
        {
            if (Blocks(_attention)) return;
            var soon = Now + SoonDelay;
            if (soon < _nextRunUtc) _nextRunUtc = soon;
        }
        _log.LogDebug("Sync requested soon: {Reason}", reason);
        Raise();
    }

    /// <summary>The user did something that may have fixed the problem (reconnected, changed settings): clear it and try again soon.</summary>
    public void UserResolved(string what)
    {
        lock (_lock)
        {
            _attention = Attention.None;
            _attentionDetail = null;
            _failures = 0;
        }
        _log.LogInformation("User action: {What}", what);
        RequestSoon(what);
    }

    /// <summary>Called by a timer. Runs an automatic sync if one is due.</summary>
    public Task<RunReport> TickAsync(CancellationToken ct = default) =>
        IsDue ? RunAsync(new SyncRequest(SyncMode.Apply), "scheduled", ct) : Task.FromResult(RunReport.NotRun);

    /// <summary>Runs a sync now (ignores pause and blocking states). Returns <see cref="RunReport.NotRun"/> if one is already running.</summary>
    public async Task<RunReport> RunAsync(SyncRequest request, string trigger, CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct).ConfigureAwait(false)) return RunReport.NotRun;
        try
        {
            lock (_lock) _running = true;
            Raise();
            _log.LogInformation("Starting {Mode} sync ({Trigger})", request.Mode, trigger);
            try
            {
                // Keep sync work off the caller's (UI) thread.
                var result = await Task.Run(() => _runner.RunAsync(request, ct), ct).ConfigureAwait(false);
                await OnResultAsync(request, result, ct).ConfigureAwait(false);
                return new RunReport(result, null, false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                _log.LogInformation("Sync cancelled");
                return RunReport.NotRun;
            }
            catch (Exception ex)
            {
                await OnErrorAsync(request, ex, ct).ConfigureAwait(false);
                return new RunReport(null, ex, false);
            }
        }
        finally
        {
            lock (_lock) _running = false;
            _gate.Release();
            Raise();
        }
    }

    private async Task OnResultAsync(SyncRequest request, SyncResult result, CancellationToken ct)
    {
        _log.LogInformation("Sync finished: {Outcome} ({Summary})", result.Outcome, result.Plan.Summary);
        var preview = request.Mode == SyncMode.DryRun;
        lock (_lock)
        {
            _lastResult = result;
            if (!preview) _nextRunUtc = Now + Interval;
            switch (result.Outcome)
            {
                case SyncOutcome.Applied or SyncOutcome.NoChanges:
                    Set(Attention.None, null);
                    _failures = 0;
                    break;
                case SyncOutcome.Held:
                    Set(Attention.Held, result.Plan.HoldReason);
                    break;
                case SyncOutcome.NeedsFirstSyncApproval:
                    Set(Attention.ApproveFirstSync, "Check the preview of what will be copied to Gmail, then approve it.");
                    break;
                case SyncOutcome.DryRun:
                    // A preview reached both accounts, so sign-in problems are gone; anything else stays as it was.
                    if (_attention is Attention.ReconnectGoogle or Attention.ReconnectMicrosoft or Attention.NotConfigured)
                        Set(Attention.None, null);
                    break;
            }
        }
        if (preview) return;
        if (result.Outcome is SyncOutcome.Applied or SyncOutcome.NoChanges)
            await _health.SuccessAsync(result.Plan.Summary, ct).ConfigureAwait(false);
        else
            await _health.FailAsync($"{result.Outcome}: {result.Plan.Summary}", ct).ConfigureAwait(false);
    }

    private async Task OnErrorAsync(SyncRequest request, Exception ex, CancellationToken ct)
    {
        Attention attention;
        int failures;
        lock (_lock)
        {
            _nextRunUtc = Now + Interval;
            switch (ex)
            {
                case ReconnectRequiredException r:
                    Set(r.Account == AccountKind.Microsoft ? Attention.ReconnectMicrosoft : Attention.ReconnectGoogle, r.Message);
                    break;
                case AccountMismatchException m:
                    Set(Attention.WrongAccount, m.Message);
                    break;
                case NotConfiguredException n:
                    Set(Attention.NotConfigured, n.Message);
                    break;
                default:
                    _failures++;
                    _nextRunUtc = Now + Backoff(_failures);
                    if (_failures >= FailuresBeforeAlert) Set(Attention.SyncFailing, ex.Message);
                    break;
            }
            attention = _attention;
            failures = _failures;
        }

        if (ex is ReconnectRequiredException or AccountMismatchException or NotConfiguredException)
            _log.LogWarning("Sync needs attention: {Message}", ex.Message);
        else
            _log.LogError(ex, "Sync failed ({Failures} in a row)", failures);

        if (attention != Attention.None && request.Mode == SyncMode.Apply)
            await _health.FailAsync($"{attention}: {ex.Message}", ct).ConfigureAwait(false);
    }

    /// <summary>2, 4, 8… minutes, never longer than the normal interval.</summary>
    internal TimeSpan Backoff(int failures)
    {
        var minutes = Math.Pow(2, Math.Min(failures, 10));
        var backoff = TimeSpan.FromMinutes(minutes);
        return backoff < Interval ? backoff : Interval;
    }

    private void Set(Attention attention, string? detail)
    {
        _attention = attention;
        _attentionDetail = detail;
    }

    public SyncStatus Status
    {
        get
        {
            Attention attention;
            string? detail;
            bool running;
            DateTimeOffset next;
            SyncResult? last;
            lock (_lock)
            {
                attention = _attention;
                detail = _attentionDetail;
                running = _running;
                next = _nextRunUtc;
                last = _lastResult;
            }
            var paused = PausedUntil;
            var lastSuccess = DateTimeOffset.TryParse(_state.GetValue(StateKeys.LastSuccessUtc), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var ls)
                ? ls : (DateTimeOffset?)null;

            var level = running ? StatusLevel.Syncing
                : attention == Attention.SyncFailing ? StatusLevel.Error
                : attention != Attention.None ? StatusLevel.Attention
                : paused is not null ? StatusLevel.Paused
                : StatusLevel.Ok;

            var headline = level switch
            {
                StatusLevel.Syncing => "Syncing…",
                StatusLevel.Paused => $"Paused until {Friendly(paused!.Value)}",
                StatusLevel.Ok => lastSuccess is null ? "Waiting for the first sync" : "Up to date",
                _ => attention switch
                {
                    Attention.NotConfigured => "Setup isn't finished",
                    Attention.ReconnectMicrosoft => "Reconnect your Microsoft account",
                    Attention.ReconnectGoogle => "Reconnect your Google account",
                    Attention.WrongAccount => "Signed in to a different account",
                    Attention.ApproveFirstSync => "Review and approve the first sync",
                    Attention.Held => "Sync paused for safety",
                    Attention.SyncFailing => "Sync isn't working",
                    _ => attention.ToString(),
                },
            };
            if (level is StatusLevel.Ok or StatusLevel.Paused or StatusLevel.Syncing)
                detail = lastSuccess is null ? null : $"Last synced {Friendly(lastSuccess.Value)}";

            var showNext = !running && paused is null && !Blocks(attention);
            return new SyncStatus(level, attention, headline, detail, running, lastSuccess, showNext ? next : null, paused, last);
        }
    }

    /// <summary>"3:42 PM" today, "Tue 3:42 PM" this week, otherwise a short date.</summary>
    public static string Friendly(DateTimeOffset utc, DateTimeOffset? nowUtc = null)
    {
        var local = utc.ToLocalTime();
        var now = (nowUtc ?? DateTimeOffset.UtcNow).ToLocalTime();
        if (local.Date == now.Date) return local.ToString("t", CultureInfo.CurrentCulture);
        if (Math.Abs((local.Date - now.Date).TotalDays) < 7) return local.ToString("ddd t", CultureInfo.CurrentCulture);
        return local.ToString("g", CultureInfo.CurrentCulture);
    }

    private void Raise()
    {
        var handler = StatusChanged;
        if (handler is null) return;
        try { handler(Status); }
        catch (Exception ex) { _log.LogError(ex, "Status handler failed"); }
    }
}
