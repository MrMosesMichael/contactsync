using System.Text.Json;
using System.Text.Json.Serialization;
using ContactSync.Core.Abstractions;
using ContactSync.Core.Model;

namespace ContactSync.Hosting;

/// <summary>
/// Developer/test source: reads (and, for Gmail → Outlook and two-way, writes) contacts in a JSON file instead of
/// Outlook, so every sync mode can be exercised against a test Google account without Microsoft access. Writes
/// behave like Outlook's: the stored contact is the one fitted to Outlook's slots. Enabled in the tray app only via
/// the CONTACTSYNC_TEST_SOURCE environment variable.
/// </summary>
public sealed class JsonFileContactSource(string path) : IWritableContactSource
{
    private static readonly JsonSerializerOptions Options = new()
    {
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly SemaphoreSlim _gate = new(1, 1);

    public Task<AccountInfo> GetAccountAsync(CancellationToken ct) =>
        Task.FromResult(new AccountInfo($"file:{Path.GetFullPath(path)}", $"test file {Path.GetFileName(path)}"));

    public async Task<IReadOnlyList<Contact>> ReadAllAsync(CancellationToken ct) =>
        (await LoadAsync(ct).ConfigureAwait(false)).Select(ContactNormalizer.Normalize).ToList();

    public Task<Contact> CreateAsync(Contact desired, string? linkedId, string? folderId, CancellationToken ct) =>
        MutateAsync(list =>
        {
            var created = Stored(desired, $"T-{Guid.NewGuid():N}", linkedId, folderId, folderPath: null);
            list.Add(created);
            return created;
        }, ct);

    public Task<Contact> UpdateAsync(string existingId, Contact desired, string? linkedId, CancellationToken ct) =>
        MutateAsync(list =>
        {
            var i = IndexOf(list, existingId);
            var updated = Stored(desired, existingId, linkedId, list[i].FolderId, list[i].FolderPath);
            list[i] = updated;
            return updated;
        }, ct);

    public Task SetLinkAsync(string existingId, string? linkedId, CancellationToken ct) =>
        MutateAsync(list =>
        {
            var i = IndexOf(list, existingId);
            list[i] = list[i] with { LinkedId = linkedId, ModifiedUtc = DateTimeOffset.UtcNow };
            return list[i];
        }, ct);

    public Task DeleteAsync(string existingId, CancellationToken ct) =>
        MutateAsync(list =>
        {
            var i = list.FindIndex(c => c.SourceId == existingId);
            if (i < 0) return null!;
            var gone = list[i];
            list.RemoveAt(i);
            return gone;
        }, ct);

    private static Contact Stored(Contact desired, string id, string? linkedId, string? folderId, string? folderPath) =>
        OutlookShape.Project(desired) with
        {
            SourceId = id,
            LinkedId = linkedId,
            FolderId = folderId,
            FolderPath = folderPath,
            ModifiedUtc = DateTimeOffset.UtcNow,
        };

    private int IndexOf(List<Contact> list, string id)
    {
        var i = list.FindIndex(c => c.SourceId == id);
        if (i < 0) throw new InvalidOperationException($"Contact {id} isn't in {path} any more.");
        return i;
    }

    private async Task<List<Contact>> LoadAsync(CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<List<Contact>>(stream, Options, ct).ConfigureAwait(false)
               ?? throw new InvalidDataException($"{path} doesn't contain a JSON array of contacts.");
    }

    private async Task<Contact> MutateAsync(Func<List<Contact>, Contact> change, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var list = await LoadAsync(ct).ConfigureAwait(false);
            var result = change(list);
            var tmp = path + ".tmp";
            await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(list, WriteOptions), ct).ConfigureAwait(false);
            File.Move(tmp, path, overwrite: true);
            return result;
        }
        finally { _gate.Release(); }
    }
}
