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

    public Task<AccountInfo> GetAccountAsync(CancellationToken ct) =>
        Task.FromResult(new AccountInfo($"file:{Path.GetFullPath(path)}", $"test file {Path.GetFileName(path)}"));

    public async Task<IReadOnlyList<Contact>> ReadAllAsync(CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var contacts = await JsonSerializer.DeserializeAsync<List<Contact>>(stream, Options, ct).ConfigureAwait(false)
                       ?? throw new InvalidDataException($"{path} doesn't contain a JSON array of contacts.");
        return contacts.Select(ContactNormalizer.Normalize).ToList();
    }
}
