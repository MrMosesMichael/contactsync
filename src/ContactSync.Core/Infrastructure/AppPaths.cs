namespace ContactSync.Core.Infrastructure;

/// <summary>
/// All on-disk locations. Windows: %LOCALAPPDATA%\ContactSync. macOS (dev): ~/Library/Application Support/ContactSync.
/// Set CONTACTSYNC_HOME to use a different folder (tests, side-by-side dev profiles).
/// </summary>
public sealed class AppPaths
{
    public string Root { get; }
    public string SettingsFile => Path.Combine(Root, "settings.json");
    public string StateDb => Path.Combine(Root, "state.db");
    public string SecretsDir => Path.Combine(Root, "secrets");
    public string LogsDir => Path.Combine(Root, "logs");
    public string BackupsDir => Path.Combine(Root, "backups");
    public string ReportsDir => Path.Combine(Root, "reports");

    public AppPaths(string root) => Root = root;

    public static AppPaths Default()
    {
        var overridden = Environment.GetEnvironmentVariable("CONTACTSYNC_HOME");
        var root = !string.IsNullOrWhiteSpace(overridden)
            ? overridden
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ContactSync");
        return new AppPaths(root);
    }

    public AppPaths EnsureCreated()
    {
        foreach (var dir in new[] { Root, SecretsDir, LogsDir, BackupsDir, ReportsDir })
            Directory.CreateDirectory(dir);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(SecretsDir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return this;
    }
}
