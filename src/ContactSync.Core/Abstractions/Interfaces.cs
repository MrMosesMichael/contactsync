using ContactSync.Core.Matching;
using ContactSync.Core.Model;
using ContactSync.Core.Planning;

namespace ContactSync.Core.Abstractions;

/// <summary>The master address book (Outlook / Microsoft 365).</summary>
public interface IContactSource
{
    Task<AccountInfo> GetAccountAsync(CancellationToken ct);

    /// <summary>
    /// Returns every contact in scope. Must either return the COMPLETE set or throw:
    /// a partial result would be planned as mass deletions.
    /// </summary>
    Task<IReadOnlyList<Contact>> ReadAllAsync(CancellationToken ct);
}

/// <summary>
/// Outlook with writes, for Gmail → Outlook and two-way sync, and for merges that keep Gmail's details.
/// Every write sends the contact fitted to Outlook's slots (<see cref="OutlookShape.Project"/>) and replaces all
/// synced fields, so what Outlook holds afterwards is exactly the projected contact.
/// </summary>
public interface IWritableContactSource : IContactSource
{
    /// <summary>Creates a contact in the default Contacts folder (or <paramref name="folderId"/>), marked as linked
    /// to <paramref name="linkedId"/>. Returns it as Outlook stored it. Not retried on network errors: a lost
    /// response could otherwise create it twice.</summary>
    Task<Contact> CreateAsync(Contact desired, string? linkedId, string? folderId, CancellationToken ct);

    /// <summary>Replaces the synced fields of <paramref name="existingId"/> with <paramref name="desired"/> and sets
    /// its link marker. Returns it as Outlook stored it.</summary>
    Task<Contact> UpdateAsync(string existingId, Contact desired, string? linkedId, CancellationToken ct);

    /// <summary>Sets or clears only the link marker.</summary>
    Task SetLinkAsync(string existingId, string? linkedId, CancellationToken ct);

    /// <summary>Deletes a contact. Outlook keeps it in Deleted Items, where it can be restored.</summary>
    Task DeleteAsync(string existingId, CancellationToken ct);
}

/// <summary>The mirror address book (Gmail).</summary>
public interface IContactTarget
{
    /// <summary>Largest number of contacts per create/update/delete call.</summary>
    int MaxBatchSize { get; }

    Task<AccountInfo> GetAccountAsync(CancellationToken ct);

    /// <summary>Returns every contact in the account, managed and Gmail-only. Complete or throws.</summary>
    Task<IReadOnlyList<TargetContact>> ReadAllAsync(CancellationToken ct);

    /// <summary>Writes a full backup of every contact into <paramref name="directory"/>. Returns the files written.</summary>
    Task<IReadOnlyList<string>> ExportBackupAsync(string directory, CancellationToken ct);

    /// <summary>
    /// Makes sure every label in <paramref name="desiredLabels"/> exists. <paramref name="ownedLabels"/>
    /// are labels the sync manages; on update they're replaced on managed contacts, while any
    /// other labels (starred, the user's own labels) are preserved.
    /// </summary>
    Task PrepareLabelsAsync(IReadOnlyCollection<string> desiredLabels, IReadOnlyCollection<string> ownedLabels, CancellationToken ct);

    Task<IReadOnlyList<TargetContact>> CreateAsync(IReadOnlyList<CreateOp> ops, CancellationToken ct);

    Task<IReadOnlyList<TargetContact>> UpdateAsync(IReadOnlyList<UpdateOp> ops, CancellationToken ct);

    /// <summary>
    /// Deletes contacts. Implementations must refuse to delete a contact that isn't managed, unless
    /// <paramref name="userApprovedGmailOnly"/> is set: the user merged these Gmail-only duplicates with their Outlook contacts.
    /// </summary>
    Task DeleteAsync(IReadOnlyList<TargetContact> contacts, bool userApprovedGmailOnly, CancellationToken ct);

    /// <summary>Stops syncing these contacts without deleting them: removes ContactSync's marker and the labels it
    /// manages, so each becomes an ordinary Gmail contact.</summary>
    Task UnlinkAsync(IReadOnlyList<TargetContact> contacts, CancellationToken ct);

    /// <summary>Replaces a contact's details (names, emails, phones, addresses, organization, birthday, websites,
    /// notes) and nothing else: its labels, star, photo and any marker stay as they are. Used when a duplicate
    /// review keeps Outlook's details or combines both. Reads the contact first, so it works on a fresh instance.</summary>
    Task ReplaceDetailsAsync(TargetContact existing, Contact details, CancellationToken ct);
}

/// <summary>Persisted sync state. Everything here can be rebuilt from the clientData markers on Google contacts.</summary>
public interface ISyncStateStore
{
    IReadOnlyDictionary<string, LinkState> GetLinks();
    void UpsertLinks(IEnumerable<LinkState> links);
    void RemoveLinksByResourceName(IEnumerable<string> resourceNames);
    void RemoveLinksBySourceId(IEnumerable<string> sourceIds);
    void ClearLinks();

    IReadOnlyList<MatchDecision> GetMatchDecisions();
    void SaveMatchDecision(MatchDecision decision);
    void RemoveMatchDecisions(IEnumerable<MatchKey> keys);
    void ClearMatchDecisions();

    string? GetValue(string key);
    void SetValue(string key, string? value);

    long StartRun(string mode);
    void FinishRun(long runId, string outcome, string summary);
    IReadOnlyList<RunRecord> GetRecentRuns(int count);
}

/// <summary>Small secrets (OAuth refresh tokens). Encrypted at rest on Windows.</summary>
public interface ISecretStore
{
    string? Get(string name);
    void Set(string name, string value);
    void Delete(string name);
    IEnumerable<string> List(string prefix);
}

/// <param name="ContentHash">Hash of the Outlook content we last wrote (also stored on the Google contact).</param>
/// <param name="GmailHash">Hash of the Gmail contact exactly as Google returned it right after our last write.
/// If the live Gmail contact hashes differently, someone edited it on the phone or in Gmail.
/// (Google etags can't be used for this; they're shared across contacts.)</param>
/// <param name="BaseJson">Two-way: the contact both sides agreed on after the last sync (canonical JSON), the common
/// ancestor for three-way merges. Null until the first two-way sync of this pair.</param>
/// <param name="OutlookHash">Hash of the Outlook contact, in Outlook's shape, right after the last sync. If the live
/// contact hashes differently, it was edited in Outlook.</param>
public sealed record LinkState(
    string SourceId,
    string ResourceName,
    string ContentHash,
    string? GmailHash,
    DateTimeOffset UpdatedUtc,
    string? BaseJson = null,
    string? OutlookHash = null);

public sealed record RunRecord(long Id, DateTimeOffset StartedUtc, DateTimeOffset? FinishedUtc, string Mode, string? Outcome, string? Summary);
