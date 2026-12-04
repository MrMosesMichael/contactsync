using System.Text.Json.Serialization;

namespace ContactSync.Core.Infrastructure;

/// <summary>Which way contacts flow.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<SyncDirection>))]
public enum SyncDirection
{
    /// <summary>Outlook is the master copy; Gmail mirrors it. Contacts only in Gmail are left alone.</summary>
    OutlookToGmail,
    /// <summary>Gmail is the master copy; Outlook mirrors it. Contacts only in Outlook are left alone.</summary>
    GmailToOutlook,
    /// <summary>Changes on either side are copied to the other.</summary>
    TwoWay,
}

/// <summary>Two-way only: what wins when the same detail was changed differently on both sides between syncs.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<ConflictRule>))]
public enum ConflictRule
{
    PreferOutlook,
    PreferGmail,
    /// <summary>The side whose contact was edited more recently. Both services only record when a contact (not
    /// each detail) last changed, so this is decided per contact.</summary>
    NewestWins,
}

[JsonConverter(typeof(JsonStringEnumConverter<ScopeMode>))]
public enum ScopeMode
{
    All,
    /// <summary>Outlook: only the listed folders and/or categories. Gmail: only the chosen label.</summary>
    Filtered,
}

/// <summary>Which Outlook contacts are synced to Gmail.</summary>
public sealed class OutlookScope
{
    public ScopeMode Mode { get; set; } = ScopeMode.All;
    /// <summary>Folder paths ("Family", "Clients/Active"; "" for the default Contacts folder). A folder includes its subfolders.</summary>
    public List<string> Folders { get; set; } = [];
    /// <summary>Outlook categories. A contact is in scope if it's in a listed folder OR has a listed category.</summary>
    public List<string> Categories { get; set; } = [];

    public bool Includes(Model.Contact c)
    {
        if (Mode == ScopeMode.All) return true;
        foreach (var f in Folders)
        {
            var folder = f.Trim().Trim('/');
            if (folder.Length == 0 ? c.FolderPath is null
                : c.FolderPath is { } path && (path.Equals(folder, StringComparison.OrdinalIgnoreCase)
                                               || path.StartsWith(folder + "/", StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return c.Categories.Any(cat => Categories.Contains(cat, StringComparer.OrdinalIgnoreCase));
    }
}

/// <summary>Which Gmail contacts are synced to Outlook (Gmail → Outlook and two-way).</summary>
public sealed class GmailScope
{
    public ScopeMode Mode { get; set; } = ScopeMode.All;
    /// <summary>The Gmail label whose contacts are synced, when filtered.</summary>
    public string? Label { get; set; }

    /// <summary>The label that marks contacts for syncing, or null when every contact is in scope.</summary>
    [JsonIgnore]
    public string? FilterLabel => Mode == ScopeMode.Filtered && !string.IsNullOrWhiteSpace(Label) ? Label.Trim() : null;

    /// <param name="gmailData">A Gmail contact as read (its labels are in <see cref="Model.Contact.Categories"/>).</param>
    public bool Includes(Model.Contact gmailData) =>
        Mode == ScopeMode.All || (FilterLabel is { } l && gmailData.Categories.Contains(l, StringComparer.OrdinalIgnoreCase));
}

/// <summary>How to sync. Missing from older settings files, which load as Outlook → Gmail with everything in scope.</summary>
public sealed class SyncSettings
{
    public SyncDirection Direction { get; set; } = SyncDirection.OutlookToGmail;
    public ConflictRule Conflicts { get; set; } = ConflictRule.PreferOutlook;
    public OutlookScope OutlookScope { get; set; } = new();
    public GmailScope GmailScope { get; set; } = new();

    /// <summary>True when ContactSync may write to Outlook during a normal sync.</summary>
    [JsonIgnore]
    public bool WritesOutlook => Direction != SyncDirection.OutlookToGmail;

    /// <summary>A fingerprint of the choices that change what a sync does. When it differs from the one the user
    /// last approved, the next sync is previewed and needs approval again, like the first sync.</summary>
    public string Signature() =>
        $"{Direction}|{(Direction == SyncDirection.TwoWay ? Conflicts.ToString() : "-")}|" +
        $"o:{OutlookScope.Mode}:{string.Join(",", OutlookScope.Folders.Order(StringComparer.OrdinalIgnoreCase))}:{string.Join(",", OutlookScope.Categories.Order(StringComparer.OrdinalIgnoreCase))}|" +
        $"g:{(Direction == SyncDirection.OutlookToGmail ? "-" : $"{GmailScope.Mode}:{GmailScope.Label}")}";
}
