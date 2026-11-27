using System.IO.Compression;
using System.Net;
using ContactSync.Core.Engine;
using ContactSync.Core.Infrastructure;
using ContactSync.Core.Planning;
using ContactSync.Hosting;
using ContactSync.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace ContactSync.Tests;

public sealed class SyncCoordinatorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "contactsync-tests", Guid.NewGuid().ToString("N"));
    private readonly AppPaths _paths;
    private readonly SqliteStateStore _state;
    private readonly ManualTime _time = new(new DateTimeOffset(2026, 3, 2, 15, 0, 0, TimeSpan.Zero));
    private readonly FakeRunner _runner = new();
    private readonly FakeHealth _health = new();
    private readonly AppSettings _settings = new() { SyncIntervalMinutes = 30 };
    private readonly SyncCoordinator _c;

    public SyncCoordinatorTests()
    {
        _paths = new AppPaths(_root).EnsureCreated();
        _state = new SqliteStateStore(_paths.StateDb);
        _c = new SyncCoordinator(_runner, _state, () => _settings, _health, NullLogger.Instance, _time);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private static SyncResult Result(SyncOutcome outcome, string? hold = null) =>
        new(outcome, new SyncPlan([], [], [], 0, 0, 0, [], hold), null, [], TimeSpan.Zero);

    [Fact]
    public async Task First_sync_waits_for_startup_delay_then_runs_on_interval()
    {
        Assert.False(_c.IsDue);
        Assert.True((await _c.TickAsync()).Skipped);

        _time.Advance(SyncCoordinator.StartupDelay);
        var r = await _c.TickAsync();
        Assert.Equal(SyncOutcome.NoChanges, r.Result!.Outcome);
        Assert.Equal(SyncMode.Apply, _runner.Requests.Single().Mode);
        Assert.Equal(["ok"], _health.Pings);

        _time.Advance(TimeSpan.FromMinutes(29));
        Assert.False(_c.IsDue);
        _time.Advance(TimeSpan.FromMinutes(1));
        Assert.True(_c.IsDue);
    }

    [Fact]
    public async Task Reconnect_needed_blocks_automatic_runs_until_the_user_fixes_it()
    {
        _time.Advance(SyncCoordinator.StartupDelay);
        _runner.Next = () => throw new ReconnectRequiredException(AccountKind.Google, "expired");

        var r = await _c.TickAsync();
        Assert.IsType<ReconnectRequiredException>(r.Error);
        Assert.Equal(Attention.ReconnectGoogle, _c.Status.Attention);
        Assert.Equal(StatusLevel.Attention, _c.Status.Level);
        Assert.Equal(["fail"], _health.Pings);

        _time.Advance(TimeSpan.FromHours(5));
        Assert.False(_c.IsDue); // no nagging loop
        _c.RequestSoon("network back");
        Assert.False(_c.IsDue);

        _runner.Next = null;
        _c.UserResolved("reconnected Google");
        Assert.Equal(Attention.None, _c.Status.Attention);
        _time.Advance(SyncCoordinator.SoonDelay);
        Assert.True(_c.IsDue);
    }

    [Fact]
    public async Task Transient_errors_back_off_and_only_alert_after_several_in_a_row()
    {
        _time.Advance(SyncCoordinator.StartupDelay);
        _runner.Next = () => throw new HttpRequestException("network down");

        await _c.TickAsync();
        Assert.Equal(Attention.None, _c.Status.Attention);
        Assert.Empty(_health.Pings);
        _time.Advance(TimeSpan.FromMinutes(2));
        Assert.True(_c.IsDue);

        await _c.TickAsync();
        _time.Advance(TimeSpan.FromMinutes(3));
        Assert.False(_c.IsDue); // second backoff is 4 minutes
        _time.Advance(TimeSpan.FromMinutes(1));

        await _c.TickAsync();
        Assert.Equal(Attention.SyncFailing, _c.Status.Attention);
        Assert.Equal(StatusLevel.Error, _c.Status.Level);
        Assert.Equal(["fail"], _health.Pings);

        // Still retried automatically (not a blocking state), and recovery clears it.
        _runner.Next = null;
        _time.Advance(TimeSpan.FromMinutes(8));
        await _c.TickAsync();
        Assert.Equal(Attention.None, _c.Status.Attention);
        Assert.Equal(StatusLevel.Ok, _c.Status.Level);
    }

    [Fact]
    public void Backoff_never_exceeds_interval()
    {
        Assert.Equal(TimeSpan.FromMinutes(2), _c.Backoff(1));
        Assert.Equal(TimeSpan.FromMinutes(16), _c.Backoff(4));
        Assert.Equal(TimeSpan.FromMinutes(30), _c.Backoff(9));
    }

    [Fact]
    public async Task Held_and_first_sync_approval_are_attention_states()
    {
        _time.Advance(SyncCoordinator.StartupDelay);
        _runner.Next = () => Result(SyncOutcome.NeedsFirstSyncApproval);
        await _c.TickAsync();
        Assert.Equal(Attention.ApproveFirstSync, _c.Status.Attention);
        Assert.NotNull(_c.Status.LastResult);

        // Approving runs even though automatic runs are blocked.
        _runner.Next = () => Result(SyncOutcome.Applied);
        var r = await _c.RunAsync(new SyncRequest(SyncMode.Apply, ApproveFirstSync: true), "approved");
        Assert.Equal(SyncOutcome.Applied, r.Result!.Outcome);
        Assert.Equal(Attention.None, _c.Status.Attention);

        _runner.Next = () => Result(SyncOutcome.Held, "would delete 80 of 100");
        _time.Advance(TimeSpan.FromMinutes(30));
        await _c.TickAsync();
        Assert.Equal(Attention.Held, _c.Status.Attention);
        Assert.Equal("would delete 80 of 100", _c.Status.Detail);
        _time.Advance(TimeSpan.FromMinutes(30));
        Assert.True(_c.IsDue); // held runs keep re-checking: Outlook may come back complete
    }

    [Fact]
    public async Task Previews_do_not_ping_or_reschedule()
    {
        _runner.Next = () => Result(SyncOutcome.DryRun);
        await _c.RunAsync(new SyncRequest(SyncMode.DryRun), "preview");
        Assert.Empty(_health.Pings);
        Assert.False(_c.IsDue);
        _time.Advance(SyncCoordinator.StartupDelay);
        Assert.True(_c.IsDue);
    }

    [Fact]
    public async Task Pause_survives_restart_and_resume_schedules_soon()
    {
        _c.Pause(TimeSpan.FromHours(1));
        _time.Advance(SyncCoordinator.StartupDelay);
        Assert.False(_c.IsDue);
        Assert.Equal(StatusLevel.Paused, _c.Status.Level);

        var restarted = new SyncCoordinator(_runner, _state, () => _settings, _health, NullLogger.Instance, _time);
        Assert.NotNull(restarted.PausedUntil);

        _time.Advance(TimeSpan.FromHours(1));
        Assert.Null(_c.PausedUntil);
        Assert.True(_c.IsDue);

        _c.Pause(TimeSpan.FromHours(24));
        _c.Resume();
        Assert.Null(_c.PausedUntil);
        await _c.TickAsync();
        Assert.Single(_runner.Requests);
    }

    [Fact]
    public async Task Never_runs_two_syncs_at_once()
    {
        var release = new TaskCompletionSource();
        _runner.Next = () => { release.Task.Wait(); return Result(SyncOutcome.NoChanges); };
        var first = _c.RunAsync(new SyncRequest(SyncMode.Apply), "manual");
        await Task.Delay(50);
        Assert.True(_c.Status.IsRunning);
        Assert.Equal(StatusLevel.Syncing, _c.Status.Level);

        var second = await _c.RunAsync(new SyncRequest(SyncMode.Apply), "manual again");
        Assert.True(second.Skipped);

        release.SetResult();
        Assert.False((await first).Skipped);
        Assert.False(_c.Status.IsRunning);
    }

    [Fact]
    public async Task Healthcheck_posts_to_success_and_fail_urls_and_swallows_errors()
    {
        var handler = new RecordingHandler();
        var url = "https://hc-ping.com/abc";
        var hc = new HealthcheckReporter(() => url, NullLogger.Instance, handler);
        await hc.SuccessAsync("create 1", default);
        await hc.FailAsync("Held: x", default);
        Assert.Equal(["https://hc-ping.com/abc", "https://hc-ping.com/abc/fail"], handler.Urls);

        handler.Throw = true;
        await hc.SuccessAsync("ignored", default); // no exception

        url = "";
        await hc.SuccessAsync("not configured", default);
        Assert.Equal(2, handler.Urls.Count);
    }

    [Fact]
    public void Diagnostics_zip_has_logs_and_redacted_settings_but_no_secrets()
    {
        var s = new AppSettings { HealthcheckUrl = "https://hc-ping.com/0123456789abcdef" };
        s.Google.ClientId = "id";
        s.Google.ClientSecret = "TOP-SECRET";
        s.Save(_paths.SettingsFile);
        File.WriteAllText(Path.Combine(_paths.LogsDir, "contactsync-20260302.log"), "hello log");
        File.WriteAllText(Path.Combine(_paths.SecretsDir, "google.TokenResponse.user.secret"), "refresh-token");
        _state.SetValue(StateKeys.GoogleAccountName, "him@gmail.com");

        var zipPath = DiagnosticsExporter.Export(_paths, _state, Path.Combine(_root, "out"), _c.Status);

        using var zip = ZipFile.OpenRead(zipPath);
        var names = zip.Entries.Select(e => e.FullName).ToList();
        Assert.Contains("logs/contactsync-20260302.log", names);
        Assert.DoesNotContain(names, n => n.Contains("secret", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".db", StringComparison.Ordinal));
        var all = string.Join("\n", zip.Entries.Select(e => new StreamReader(e.Open()).ReadToEnd()));
        Assert.DoesNotContain("TOP-SECRET", all);
        Assert.DoesNotContain("refresh-token", all);
        Assert.DoesNotContain("0123456789abcdef", all);
        Assert.Contains("him@gmail.com", all);
    }

    private sealed class ManualTime(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed class FakeRunner : ISyncRunner
    {
        public Func<SyncResult>? Next { get; set; }
        public List<SyncRequest> Requests { get; } = [];

        public Task<SyncResult> RunAsync(SyncRequest request, CancellationToken ct)
        {
            lock (Requests) Requests.Add(request);
            return Task.FromResult(Next is null ? Result(SyncOutcome.NoChanges) : Next());
        }
    }

    private sealed class FakeHealth : IHealthReporter
    {
        public List<string> Pings { get; } = [];
        public Task SuccessAsync(string message, CancellationToken ct) { Pings.Add("ok"); return Task.CompletedTask; }
        public Task FailAsync(string message, CancellationToken ct) { Pings.Add("fail"); return Task.CompletedTask; }
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Urls { get; } = [];
        public bool Throw { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (Throw) throw new HttpRequestException("offline");
            Urls.Add(request.RequestUri!.ToString());
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
        }
    }
}
