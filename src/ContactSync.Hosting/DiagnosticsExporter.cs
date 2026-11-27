using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ContactSync.Core.Abstractions;
using ContactSync.Core.Engine;
using ContactSync.Core.Infrastructure;

namespace ContactSync.Hosting;

/// <summary>
/// Builds a zip someone can email to whoever supports the install: recent logs, settings with secrets
/// removed, sync history and state counts. Leaves out sign-in tokens, the state database, backups and
/// reports (backups and reports contain actual contacts).
/// </summary>
public static class DiagnosticsExporter
{
    public const int LogDays = 14;

    public static string Export(AppPaths paths, ISyncStateStore state, string destinationDir, SyncStatus? status = null)
    {
        Directory.CreateDirectory(destinationDir);
        var zipPath = Path.Combine(destinationDir, $"ContactSync-diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.zip");

        using (var zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            AddText(zip, "info.txt", Info(paths, state, status));
            AddText(zip, "settings.json", RedactedSettings(paths.SettingsFile));
            AddText(zip, "runs.txt", Runs(state));

            if (Directory.Exists(paths.LogsDir))
            {
                var cutoff = DateTime.Now.AddDays(-LogDays);
                foreach (var log in new DirectoryInfo(paths.LogsDir).GetFiles("*.log").Where(f => f.LastWriteTime >= cutoff))
                {
                    // The running app keeps today's log open; share access so we can still read it.
                    using var source = new FileStream(log.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var target = zip.CreateEntry($"logs/{log.Name}", CompressionLevel.Optimal).Open();
                    source.CopyTo(target);
                }
            }
        }
        return zipPath;
    }

    private static string Info(AppPaths paths, ISyncStateStore state, SyncStatus? status)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Exported:      {DateTimeOffset.Now:O}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Version:       {typeof(DiagnosticsExporter).Assembly.GetName().Version}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"OS:            {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine(CultureInfo.InvariantCulture, $".NET:          {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Data folder:   {paths.Root}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"Test source:   {Environment.GetEnvironmentVariable(AppHost.TestSourceVariable) ?? "(none)"}");
        sb.AppendLine();
        foreach (var key in new[]
                 {
                     StateKeys.MicrosoftAccountName, StateKeys.GoogleAccountName, StateKeys.FirstSyncApproved,
                     StateKeys.LastSuccessUtc, StateKeys.LastBackupUtc, StateKeys.OwnedLabels, SyncCoordinator.PausedUntilKey,
                 })
            sb.AppendLine(CultureInfo.InvariantCulture, $"{key,-22} {state.GetValue(key) ?? "(not set)"}");
        sb.AppendLine(CultureInfo.InvariantCulture, $"{"links",-22} {state.GetLinks().Count}");
        if (status is not null)
        {
            sb.AppendLine();
            sb.AppendLine(CultureInfo.InvariantCulture, $"Status:        {status.Level} / {status.Attention}: {status.Headline}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"Detail:        {status.Detail}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"Next run:      {status.NextRunUtc?.ToString("O") ?? "-"}");
        }
        return sb.ToString();
    }

    private static string Runs(ISyncStateStore state)
    {
        var sb = new StringBuilder();
        foreach (var r in state.GetRecentRuns(200))
            sb.AppendLine(CultureInfo.InvariantCulture, $"#{r.Id,-5} {r.StartedUtc:O} {(r.FinishedUtc - r.StartedUtc)?.TotalSeconds,6:0.0}s {r.Mode,-7} {r.Outcome ?? "(running)",-22} {r.Summary}");
        return sb.ToString();
    }

    internal static string RedactedSettings(string settingsFile)
    {
        if (!File.Exists(settingsFile)) return "{}";
        try
        {
            var node = JsonNode.Parse(File.ReadAllText(settingsFile));
            if (node?["google"] is JsonObject google && google.ContainsKey("clientSecret"))
                google["clientSecret"] = google["clientSecret"] is null ? null : "(redacted)";
            if (node?["healthcheckUrl"] is JsonValue hc && hc.TryGetValue<string>(out var url) && url.Length > 12)
                node["healthcheckUrl"] = url[..^8] + "…"; // enough to recognise it, not enough to ping it
            return node?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? "{}";
        }
        catch (JsonException ex)
        {
            return $"settings.json could not be parsed: {ex.Message}";
        }
    }

    private static void AddText(ZipArchive zip, string name, string text)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
        writer.Write(text);
    }
}
