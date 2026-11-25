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

namespace ContactSync.Cli;

/// <summary>Wires the pieces together. (The tray app will get the same composition in Phase 3.)</summary>
internal sealed class AppHost : IDisposable
{
    public AppPaths Paths { get; }
    public AppSettings Settings { get; }
    public ILoggerFactory Loggers { get; }
    public FileSecretStore Secrets { get; }
    public SqliteStateStore State { get; }

    private MicrosoftAuth? _microsoftAuth;
    private GoogleAuth? _googleAuth;

    private AppHost(AppPaths paths, AppSettings settings, ILoggerFactory loggers)
    {
        Paths = paths;
        Settings = settings;
        Loggers = loggers;
        Secrets = new FileSecretStore(paths.SecretsDir);
        State = new SqliteStateStore(paths.StateDb);
    }

    public static AppHost Create(bool verbose)
    {
        var paths = AppPaths.Default().EnsureCreated();
        var settings = AppSettings.Load(paths.SettingsFile);

        var level = verbose ? LogEventLevel.Debug
            : Enum.TryParse<LogEventLevel>(settings.LogLevel, ignoreCase: true, out var l) ? l : LogEventLevel.Information;
        var serilog = new LoggerConfiguration()
            .MinimumLevel.Is(level)
            .MinimumLevel.Override("System.Net.Http", LogEventLevel.Warning)
            .WriteTo.Console(outputTemplate: "{Timestamp:HH:mm:ss} {Level:u3} {Message:lj}{NewLine}{Exception}")
            .WriteTo.File(
                Path.Combine(paths.LogsDir, "contactsync-.log"),
                rollingInterval: RollingInterval.Day,
                retainedFileCountLimit: 30,
                outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} [{Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}")
            .CreateLogger();

        return new AppHost(paths, settings, new SerilogLoggerFactory(serilog, dispose: true));
    }

    public ILogger<T> Logger<T>() => Loggers.CreateLogger<T>();

    public async Task<MicrosoftAuth> MicrosoftAuthAsync() =>
        _microsoftAuth ??= await MicrosoftAuth.CreateAsync(Settings.Microsoft, Paths, Loggers.CreateLogger("MicrosoftAuth")).ConfigureAwait(false);

    public GoogleAuth GoogleAuth() =>
        _googleAuth ??= new GoogleAuth(Settings.Google, Secrets, Loggers.CreateLogger("GoogleAuth"));

    public async Task<GraphContactSource> SourceAsync() =>
        new(await MicrosoftAuthAsync().ConfigureAwait(false), Settings.ExcludedFolders, Logger<GraphContactSource>());

    public GooglePeopleTarget Target() => new(GoogleAuth(), Logger<GooglePeopleTarget>());

    public async Task<SyncEngine> EngineAsync(string? sourceFile = null)
    {
        IContactSource source = sourceFile is null
            ? await SourceAsync().ConfigureAwait(false)
            : new JsonFileContactSource(sourceFile);
        return new SyncEngine(source, Target(), State, Settings, Paths, Logger<SyncEngine>());
    }

    public void SaveSettings() => Settings.Save(Paths.SettingsFile);

    public void Dispose() => Loggers.Dispose();
}
