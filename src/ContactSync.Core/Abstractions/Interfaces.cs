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

    /// <summary>
    /// Adds details to an existing contact (when a Gmail duplicate is merged into it). Never removes or
    /// overwrites anything already there; details that don't fit the contact's fields go into its notes.
    /// </summary>
    Task AddDetailsAsync(string sourceId, ContactAdditions additions, CancellationToken ct);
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
    /// <paramref name="userApprovedGmailOnly"/> is set: the user merged these Gmail-only duplicates into Outlook.
    /// </summary>
    Task DeleteAsync(IReadOnlyList<TargetContact> contacts, bool userApprovedGmailOnly, CancellationToken ct);
}

/// <summary>Persisted sync state. Everything here can be rebuilt from the clientData markers on Google contacts.</summary>
public interface ISyncStateStore
{
    IReadOnlyDictionary<string, LinkState> GetLinks();
    void UpsertLinks(IEnumerable<LinkState> links);
    void RemoveLinksByResourceName(IEnumerable<string> resourceNames);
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
public sealed record LinkState(string SourceId, string ResourceName, string ContentHash, string? GmailHash, DateTimeOffset UpdatedUtc);

public sealed record RunRecord(long Id, DateTimeOffset StartedUtc, DateTimeOffset? FinishedUtc, string Mode, string? Outcome, string? Summary);
