using System.Text.Json;
using System.Text.Json.Serialization;
using ContactSync.Core.Abstractions;
using ContactSync.Core.Matching;
using ContactSync.Core.Model;

namespace ContactSync.Hosting;

/// <summary>
/// Developer/test source: reads contacts from a JSON file instead of Outlook, so the Gmail write path
/// can be exercised against a test account without Microsoft access. Enabled in the tray app only via the CONTACTSYNC_TEST_SOURCE environment variable.
/// </summary>
public sealed class JsonFileContactSource(string path) : IContactSource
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

    public Task<AccountInfo> GetAccountAsync(CancellationToken ct) =>
        Task.FromResult(new AccountInfo($"file:{Path.GetFullPath(path)}", $"test file {Path.GetFileName(path)}"));

    public async Task<IReadOnlyList<Contact>> ReadAllAsync(CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var contacts = await JsonSerializer.DeserializeAsync<List<Contact>>(stream, Options, ct).ConfigureAwait(false)
                       ?? throw new InvalidDataException($"{path} doesn't contain a JSON array of contacts.");
        return contacts.Select(ContactNormalizer.Normalize).ToList();
    }

    /// <summary>Applies a merge the same way Outlook would (same fixed slots), so merges can be tried in test mode.</summary>
    public async Task AddDetailsAsync(string sourceId, ContactAdditions additions, CancellationToken ct)
    {
        var contacts = (await ReadAllAsync(ct).ConfigureAwait(false)).ToList();
        var i = contacts.FindIndex(c => c.SourceId == sourceId);
        if (i < 0) throw new InvalidOperationException($"Contact {sourceId} isn't in {path} any more.");
        var remaining = additions.Except(contacts[i]);
        if (remaining.IsEmpty) return;
        var placement = OutlookPlacement.Plan(OutlookPlacement.SlotsOf(contacts[i]), remaining, DateTimeOffset.Now);
        contacts[i] = placement.ApplyTo(contacts[i]);
        var tmp = path + ".tmp";
        await File.WriteAllTextAsync(tmp, JsonSerializer.Serialize(contacts, WriteOptions), ct).ConfigureAwait(false);
        File.Move(tmp, path, overwrite: true);
    }
}
