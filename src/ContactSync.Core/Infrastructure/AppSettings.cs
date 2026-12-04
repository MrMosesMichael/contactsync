using System.Text.Json;
using System.Text.Json.Serialization;
using ContactSync.Core.Planning;

namespace ContactSync.Core.Infrastructure;

/// <summary>
/// User-editable settings (settings.json). Holds no secrets: the Microsoft IDs and the Google
/// "desktop app" client ID/secret are public by design (installed-app OAuth clients can't keep secrets).
/// Refresh tokens live in <see cref="Abstractions.ISecretStore"/>, never here.
/// </summary>
public sealed class AppSettings
{
    public MicrosoftSettings Microsoft { get; set; } = new();
    public GoogleSettings Google { get; set; } = new();

    public int SyncIntervalMinutes { get; set; } = 30;
    public bool AutoUpdateEnabled { get; set; } = true;
    public string? HealthcheckUrl { get; set; }
    public string LogLevel { get; set; } = "Information";

    /// <summary>Outlook contact folders to skip, by name, at any depth. Defaults cover Exchange's hidden system folders.</summary>
    public List<string> ExcludedFolders { get; set; } =
    [
        "Recipient Cache",
        "Organizational Contacts",
        "GAL Contacts",
        "PeopleCentricConversation Buddies",
        "PersonMetadata",
        "Companies",
        "Skype for Business Contacts",
        "Suggested Contacts",
    ];

    public SafetyOptions Safety { get; set; } = new();

    /// <summary>Direction, conflict rule and which contacts are in scope.</summary>
    public SyncSettings Sync { get; set; } = new();

    public int BackupsToKeep { get; set; } = 10;
    public int BackupIntervalDays { get; set; } = 7;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public static AppSettings Load(string path)
    {
        if (!File.Exists(path)) return new AppSettings();
        var json = File.ReadAllText(path);
        return JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();
    }

    /// <summary>Atomic save: write a temp file, then replace, so a crash can't leave a half-written settings file.</summary>
    public void Save(string path)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(this, JsonOptions));
        File.Move(tmp, path, overwrite: true);
    }
}

public sealed class MicrosoftSettings
{
    public string? TenantId { get; set; }
    public string? ClientId { get; set; }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(TenantId) && !string.IsNullOrWhiteSpace(ClientId);
}

public sealed class GoogleSettings
{
    public string? ClientId { get; set; }
    public string? ClientSecret { get; set; }

    public bool IsConfigured => !string.IsNullOrWhiteSpace(ClientId) && !string.IsNullOrWhiteSpace(ClientSecret);
}
