using ContactSync.Core.Abstractions;
using ContactSync.Core.Engine;
using ContactSync.Core.Infrastructure;
using ContactSync.Google;
using ContactSync.Microsoft;
using ContactSync.Storage;
using Microsoft.Extensions.Logging;
using Serilog;
using Serilog.Events;
using Serilog.Extensions.Logging;

namespace ContactSync.Hosting;

public sealed record AppHostOptions
{
    /// <summary>Debug-level logging regardless of settings.</summary>
    public bool Verbose { get; init; }

    /// <summary>Also log to the console (CLI). The tray app logs to file only.</summary>
    public bool ConsoleLogging { get; init; } = true;

    /// <summary>Owner window for the Microsoft sign-in prompt on Windows.</summary>
    public Func<IntPtr>? ParentWindow { get; init; }

    public AppPaths? Paths { get; init; }
}

/// <summary>
/// Wires the pieces together for the CLI and the tray app. One instance per process.
/// Thread-safe for the tray's mix of UI-thread sign-ins and background syncs.
/// </summary>
public sealed class AppHost : IDisposable, ISyncRunner
{
    /// <summary>
    /// TESTING ONLY: path to a JSON contacts file that replaces Outlook as the source, so the
    /// Gmail side (and the tray app) can be exercised without Microsoft access.
    /// </summary>
    public const string TestSourceVariable = "CONTACTSYNC_TEST_SOURCE";

    private readonly AppHostOptions _options;
    private readonly Lock _lock = new();
    private Task<MicrosoftAuth>? _microsoftAuth;
    private GoogleAuth? _googleAuth;

    public AppPaths Paths { get; }
    public AppSettings Settings { get; }
    public ILoggerFactory Loggers { get; }
    public FileSecretStore Secrets { get; }
    public SqliteStateStore State { get; }

    /// <summary>Set when <see cref="TestSourceVariable"/> is in effect.</summary>
    public string? TestSourceFile { get; }

    private AppHost(AppHostOptions options, AppPaths paths, AppSettings settings, ILoggerFactory loggers)
    {
        _options = options;
        Paths = paths;
        Settings = settings;
        Loggers = loggers;
        Secrets = new FileSecretStore(paths.SecretsDir);
        State = new SqliteStateStore(paths.StateDb);
        var testSource = Environment.GetEnvironmentVariable(TestSourceVariable);
        TestSourceFile = string.IsNullOrWhiteSpace(testSource) ? null : Path.GetFullPath(testSource);
    }

    public static AppHost Create(AppHostOptions? options = null)
    {
        options ??= new AppHostOptions();
        var paths = (options.Paths ?? AppPaths.Default()).EnsureCreated();
        var settings = AppSettings.Load(paths.SettingsFile);

        var level = options.Verbose ? LogEventLevel.Debug
            : Enum.TryParse<LogEventLevel>(settings.LogLevel, ignoreCase: true, out var l) ? l : LogEventLevel.Information;
        var config = new LoggerConfiguration()
            .MinimumLevel.Is(level)
            .MinimumLevel.Override("System.Net.Http", LogEventLevel.Warning)
            .WriteTo.File(
                Path.Combine(paths.LogsDir, "contactsync-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 30,
                shared: true, // CLI and tray may run at the same time
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] ({ProcessName}) {SourceContext}: {Message:lj}{NewLine}{Exception}")
            .Enrich.WithProperty("ProcessName", Path.GetFileNameWithoutExtension(Environment.ProcessPath) ?? "?");
        if (options.ConsoleLogging)
            config = config.WriteTo.Console(outputTemplate: "{Timestamp:HH:mm:ss} {Level:u3} {Message:lj}{NewLine}{Exception}");

        var host = new AppHost(options, paths, settings, new SerilogLoggerFactory(config.CreateLogger(), dispose: true));
        if (host.TestSourceFile is not null)
            host.Loggers.CreateLogger("AppHost").LogWarning("TEST MODE: reading contacts from {File} instead of Outlook", host.TestSourceFile);
        return host;
    }

    public ILogger<T> Logger<T>() => Loggers.CreateLogger<T>();

    public Task<MicrosoftAuth> MicrosoftAuthAsync()
    {
        lock (_lock)
        {
            // Don't cache a failed creation (e.g. not configured yet): retry next time.
            if (_microsoftAuth is null || _microsoftAuth.IsFaulted || _microsoftAuth.IsCanceled)
                _microsoftAuth = MicrosoftAuth.CreateAsync(Settings.Microsoft, Paths, Loggers.CreateLogger("MicrosoftAuth"), _options.ParentWindow);
            return _microsoftAuth;
        }
    }

    public GoogleAuth GoogleAuth()
    {
        lock (_lock)
            return _googleAuth ??= new GoogleAuth(Settings.Google, Secrets, Loggers.CreateLogger("GoogleAuth"));
    }

    public async Task<IWritableContactSource> SourceAsync()
    {
        if (TestSourceFile is not null) return new JsonFileContactSource(TestSourceFile);
        return new GraphContactSource(await MicrosoftAuthAsync().ConfigureAwait(false), Settings.ExcludedFolders, Logger<GraphContactSource>(),
            writeMode: Settings.Sync.WritesOutlook);
    }

    public GooglePeopleTarget Target() => new(GoogleAuth(), Logger<GooglePeopleTarget>());

    public async Task<SyncEngine> EngineAsync(IContactSource? sourceOverride = null)
    {
        var source = sourceOverride ?? await SourceAsync().ConfigureAwait(false);
        return new SyncEngine(source, Target(), State, Settings, Paths, Logger<SyncEngine>());
    }

    public async Task<SyncResult> RunAsync(SyncRequest request, CancellationToken ct) =>
        await (await EngineAsync().ConfigureAwait(false)).RunAsync(request, ct).ConfigureAwait(false);

    /// <summary>Saves settings. Sign-in objects are rebuilt on next use, in case app registration IDs changed.</summary>
    public void SaveSettings()
    {
        Settings.Save(Paths.SettingsFile);
        lock (_lock)
        {
            _microsoftAuth = null;
            _googleAuth = null;
        }
    }

    public void Dispose() => Loggers.Dispose();
}

/// <summary>Runs one sync. Implemented by <see cref="AppHost"/>; faked in tests.</summary>
public interface ISyncRunner
{
    Task<SyncResult> RunAsync(SyncRequest request, CancellationToken ct);
}
