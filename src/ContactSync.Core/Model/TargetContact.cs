namespace ContactSync.Core.Model;

/// <summary>A contact as it currently exists in Gmail.</summary>
/// <param name="ResourceName">Google resource name, e.g. "people/c123".</param>
/// <param name="Etag">Google etag; changes whenever the contact is edited anywhere.</param>
/// <param name="ManagedSourceId">Outlook ID from our clientData marker. Null means a Gmail-only contact that the sync must never modify or delete.</param>
/// <param name="ManagedHash">Content hash from our clientData marker at the time we last wrote it.</param>
/// <param name="Data">The contact's content, mapped to the canonical model (SourceId = ResourceName).</param>
public sealed record TargetContact(
    string ResourceName,
    string? Etag,
    string? ManagedSourceId,
    string? ManagedHash,
    Contact Data)
{
    public bool IsManaged => ManagedSourceId is not null;
}

public sealed record AccountInfo(string Id, string DisplayName);
