using System.Net;
using ContactSync.Core.Abstractions;
using ContactSync.Core.Infrastructure;
using ContactSync.Core.Matching;
using ContactSync.Core.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Graph;
using Microsoft.Graph.Models;
using Microsoft.Graph.Models.ODataErrors;
using Microsoft.Kiota.Abstractions;
using Microsoft.Kiota.Abstractions.Authentication;
using Microsoft.Kiota.Abstractions.Serialization;
using KiotaParsable = Microsoft.Kiota.Abstractions.Serialization.IParsable;
using Contact = ContactSync.Core.Model.Contact;
using GContact = Microsoft.Graph.Models.Contact;

namespace ContactSync.Microsoft;

/// <summary>
/// Reads the signed-in user's contacts (default Contacts folder plus every subfolder) through Microsoft Graph.
/// Uses immutable IDs, so a contact keeps its identity when it moves between folders.
/// </summary>
public sealed class GraphContactSource : IWritableContactSource
{
    private const string PreferImmutableIds = "IdType=\"ImmutableId\"";
    private const int PageSize = 250;

    private readonly MicrosoftAuth _auth;
    private readonly GraphServiceClient _graph;
    private readonly HashSet<string> _excludedFolders;
    private readonly ILogger<GraphContactSource> _log;
    private readonly bool _writeMode;
    private readonly GraphContactWriter _writer;

    /// <param name="writeMode">Gmail → Outlook and two-way: also read ContactSync's link markers and modification
    /// times. Off for Outlook → Gmail, whose reads stay exactly as they were.</param>
    public GraphContactSource(MicrosoftAuth auth, IEnumerable<string> excludedFolders, ILogger<GraphContactSource> log, bool writeMode = false)
    {
        _auth = auth;
        _log = log;
        _writeMode = writeMode;
        _writer = new GraphContactWriter(auth, log);
        _excludedFolders = new HashSet<string>(excludedFolders, StringComparer.OrdinalIgnoreCase);
        _graph = new GraphServiceClient(new BaseBearerTokenAuthenticationProvider(new MsalTokenProvider(auth)));
    }

    public async Task<AccountInfo> GetAccountAsync(CancellationToken ct)
    {
        var token = await _auth.GetTokenSilentAsync(ct).ConfigureAwait(false);
        var id = token.UniqueId ?? token.Account.HomeAccountId?.ObjectId ?? token.Account.Username;
        return new AccountInfo(id, token.Account.Username);
    }

    public Task<IReadOnlyList<Contact>> ReadAllAsync(CancellationToken ct) =>
        Retry.RunAsync("Read Outlook contacts", ReadAllOnceAsync, Classify, _log, ct, maxAttempts: 4);

    private async Task<IReadOnlyList<Contact>> ReadAllOnceAsync(CancellationToken ct)
    {
        var result = new List<Contact>();

        // Default Contacts folder.
        var root = await _graph.Me.Contacts.GetAsync(Configure, ct).ConfigureAwait(false);
        var rootContacts = await DrainAsync<GContact, ContactCollectionResponse>(root, ct).ConfigureAwait(false);
        result.AddRange(rootContacts.Select(c => GraphContactMapper.ToContact(c, folderPath: null)));
        _log.LogInformation("Outlook folder (default Contacts): {Count} contacts", rootContacts.Count);

        // Subfolders of the default Contacts folder, recursively.
        var top = await _graph.Me.ContactFolders.GetAsync(Configure, ct).ConfigureAwait(false);
        foreach (var folder in await DrainAsync<ContactFolder, ContactFolderCollectionResponse>(top, ct).ConfigureAwait(false))
            await ReadFolderAsync(folder, parentPath: null, result, ct).ConfigureAwait(false);

        return result;
    }

    private async Task ReadFolderAsync(ContactFolder folder, string? parentPath, List<Contact> into, CancellationToken ct)
    {
        var name = folder.DisplayName ?? "(unnamed)";
        if (IsExcluded(name))
        {
            _log.LogInformation("Skipping Outlook folder {Folder} (excluded)", name);
            return;
        }

        var path = parentPath is null ? name : $"{parentPath}/{name}";
        var contactsPage = await _graph.Me.ContactFolders[folder.Id].Contacts.GetAsync(Configure, ct).ConfigureAwait(false);
        var contacts = await DrainAsync<GContact, ContactCollectionResponse>(contactsPage, ct).ConfigureAwait(false);
        into.AddRange(contacts.Select(c => GraphContactMapper.ToContact(c, path)));
        _log.LogInformation("Outlook folder {Folder}: {Count} contacts", path, contacts.Count);

        var childPage = await _graph.Me.ContactFolders[folder.Id].ChildFolders.GetAsync(Configure, ct).ConfigureAwait(false);
        foreach (var child in await DrainAsync<ContactFolder, ContactFolderCollectionResponse>(childPage, ct).ConfigureAwait(false))
            await ReadFolderAsync(child, path, into, ct).ConfigureAwait(false);
    }

    /// <summary>Excluded by name, plus GUID-named folders, which are Exchange/Teams internals, not user folders.</summary>
    public Task<Contact> CreateAsync(Contact desired, string? linkedId, string? folderId, CancellationToken ct) =>
        _writer.CreateAsync(desired, linkedId, folderId, ct);

    public Task<Contact> UpdateAsync(string existingId, Contact desired, string? linkedId, CancellationToken ct) =>
        _writer.UpdateAsync(existingId, desired, linkedId, ct);

    public Task SetLinkAsync(string existingId, string? linkedId, CancellationToken ct) => _writer.SetLinkAsync(existingId, linkedId, ct);

    public Task DeleteAsync(string existingId, CancellationToken ct) => _writer.DeleteAsync(existingId, ct);

    private bool IsExcluded(string name) =>
        _excludedFolders.Contains(name) || (name.StartsWith('{') && Guid.TryParse(name.Trim('{', '}'), out _));

    private string[] Select => _writeMode ? [.. GraphContactMapper.SelectFields, .. GraphContactMapper.WriteModeFields] : GraphContactMapper.SelectFields;

    private void Configure(RequestConfiguration<global::Microsoft.Graph.Me.Contacts.ContactsRequestBuilder.ContactsRequestBuilderGetQueryParameters> cfg)
    {
        cfg.QueryParameters.Top = PageSize;
        cfg.QueryParameters.Select = Select;
        if (_writeMode) cfg.QueryParameters.Expand = GraphContactMapper.LinkExpand;
        cfg.Headers.Add("Prefer", PreferImmutableIds);
    }

    private static void Configure(RequestConfiguration<global::Microsoft.Graph.Me.ContactFolders.ContactFoldersRequestBuilder.ContactFoldersRequestBuilderGetQueryParameters> cfg)
    {
        cfg.QueryParameters.Top = PageSize;
        cfg.Headers.Add("Prefer", PreferImmutableIds);
    }

    private void Configure(RequestConfiguration<global::Microsoft.Graph.Me.ContactFolders.Item.Contacts.ContactsRequestBuilder.ContactsRequestBuilderGetQueryParameters> cfg)
    {
        cfg.QueryParameters.Top = PageSize;
        cfg.QueryParameters.Select = Select;
        if (_writeMode) cfg.QueryParameters.Expand = GraphContactMapper.LinkExpand;
        cfg.Headers.Add("Prefer", PreferImmutableIds);
    }

    private static void Configure(RequestConfiguration<global::Microsoft.Graph.Me.ContactFolders.Item.ChildFolders.ChildFoldersRequestBuilder.ChildFoldersRequestBuilderGetQueryParameters> cfg)
    {
        cfg.QueryParameters.Top = PageSize;
        cfg.Headers.Add("Prefer", PreferImmutableIds);
    }

    /// <summary>Follows @odata.nextLink to the end. Any page failure throws, so callers never see a partial list.</summary>
    private async Task<List<T>> DrainAsync<T, TPage>(TPage? firstPage, CancellationToken ct)
        where TPage : KiotaParsable, IAdditionalDataHolder, new()
    {
        var items = new List<T>();
        if (firstPage is null) return items;
        var iterator = PageIterator<T, TPage>.CreatePageIterator(
            _graph,
            firstPage,
            item => { items.Add(item); return true; },
            req => { req.Headers.Add("Prefer", PreferImmutableIds); return req; });
        await iterator.IterateAsync(ct).ConfigureAwait(false);
        return items;
    }

    /// <summary>
    /// The Graph SDK already retries 429/503/504 with Retry-After. This catches what's left:
    /// network drops and other 5xx errors. Auth problems are never retried.
    /// </summary>
    private static TimeSpan? Classify(Exception ex) => ex switch
    {
        ReconnectRequiredException => null,
        ODataError { ResponseStatusCode: >= 500 } => TimeSpan.Zero,
        ODataError { ResponseStatusCode: (int)HttpStatusCode.TooManyRequests } => TimeSpan.FromSeconds(30),
        _ when Retry.IsNetworkError(ex) => TimeSpan.Zero,
        _ => null,
    };

    private sealed class MsalTokenProvider(MicrosoftAuth auth) : IAccessTokenProvider
    {
        public AllowedHostsValidator AllowedHostsValidator { get; } = new(["graph.microsoft.com"]);

        public async Task<string> GetAuthorizationTokenAsync(Uri uri, Dictionary<string, object>? additionalAuthenticationContext = null, CancellationToken cancellationToken = default) =>
            (await auth.GetTokenSilentAsync(cancellationToken).ConfigureAwait(false)).AccessToken;
    }
}
