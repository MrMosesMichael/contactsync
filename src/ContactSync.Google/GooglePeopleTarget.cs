using System.Net;
using ContactSync.Core.Abstractions;
using ContactSync.Core.Infrastructure;
using ContactSync.Core.Model;
using ContactSync.Core.Planning;
using Google;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Json;
using Google.Apis.PeopleService.v1;
using Google.Apis.PeopleService.v1.Data;
using Google.Apis.Services;
using Microsoft.Extensions.Logging;

namespace ContactSync.Google;

/// <summary>
/// Gmail contacts via the Google People API.
/// Managed contacts carry clientData markers (Outlook ID + content hash) and the "From Outlook" label.
/// Write calls run one after another, as Google requires for mutations on a single account.
/// </summary>
public sealed class GooglePeopleTarget : IContactTarget
{
    public const string ManagedLabel = GmailLabels.Managed;

    /// <inheritdoc cref="GmailLabels.Reserved"/>
    public static IReadOnlySet<string> ReservedLabels => GmailLabels.Reserved;

    // Gmail can take a moment to make a new label usable: a write that refers to it straight away may get 404
    // "Requested entity was not found". Writes soon after creating a label retry 404s with backoff.
    private static readonly TimeSpan NewLabelSettleTime = TimeSpan.FromMinutes(5);
    private DateTimeOffset? _labelsCreatedUtc;
    private const int PageSize = 1000;

    private readonly GoogleAuth _auth;
    private readonly ILogger<GooglePeopleTarget> _log;
    private PeopleServiceService? _service;
    private AccountInfo? _account;

    // Refreshed by ReadAllAsync / PrepareLabelsAsync.
    private Dictionary<string, string> _groupByName = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, string> _nameByGroup = new(StringComparer.Ordinal);
    private HashSet<string> _ownedGroups = new(StringComparer.Ordinal);
    private Dictionary<string, Person> _lastRead = new(StringComparer.Ordinal);

    public GooglePeopleTarget(GoogleAuth auth, ILogger<GooglePeopleTarget> log)
    {
        _auth = auth;
        _log = log;
    }

    public int MaxBatchSize => 200;

    private async Task<PeopleServiceService> ServiceAsync(CancellationToken ct)
    {
        if (_service is not null) return _service;
        var credential = await _auth.GetCredentialSilentAsync(ct).ConfigureAwait(false);
        _account = await Call("Get Google account", c => GoogleAuth.GetAccountAsync(credential, c), ct).ConfigureAwait(false);
        _service = new PeopleServiceService(new BaseClientService.Initializer
        {
            HttpClientInitializer = credential,
            ApplicationName = "ContactSync",
        });
        return _service;
    }

    public async Task<AccountInfo> GetAccountAsync(CancellationToken ct)
    {
        await ServiceAsync(ct).ConfigureAwait(false);
        return _account!;
    }

    public async Task<IReadOnlyList<TargetContact>> ReadAllAsync(CancellationToken ct)
    {
        await LoadGroupsAsync(ct).ConfigureAwait(false);
        var people = await ListPeopleAsync(PersonMapper.ReadMask, ct).ConfigureAwait(false);
        _lastRead = people.ToDictionary(p => p.ResourceName, StringComparer.Ordinal);
        return people.Select(p => PersonMapper.ToTarget(p, _nameByGroup)).ToList();
    }

    private async Task<List<Person>> ListPeopleAsync(string personFields, CancellationToken ct)
    {
        var svc = await ServiceAsync(ct).ConfigureAwait(false);
        // Google can return the same contact more than once in a listing. Keep one copy per resource name (the
        // last one seen), so a repeat can't break the read or be counted twice.
        var people = new Dictionary<string, Person>(StringComparer.Ordinal);
        var repeats = 0;
        var pageNo = 0;
        string? pageToken = null;
        do
        {
            pageNo++;
            var req = svc.People.Connections.List("people/me");
            req.PersonFields = personFields;
            req.PageSize = PageSize;
            req.PageToken = pageToken;
            req.SortOrder = PeopleResource.ConnectionsResource.ListRequest.SortOrderEnum.FIRSTNAMEASCENDING;
            req.Sources = PeopleResource.ConnectionsResource.ListRequest.SourcesEnum.READSOURCETYPECONTACT;
            var page = await Call("List Gmail contacts", req.ExecuteAsync, ct).ConfigureAwait(false);
            foreach (var p in page.Connections ?? [])
            {
                if (people.ContainsKey(p.ResourceName))
                {
                    repeats++;
                    _log.LogDebug("Gmail listed {Resource} again (page {Page})", p.ResourceName, pageNo);
                }
                people[p.ResourceName] = p;
            }
            pageToken = page.NextPageToken;
        } while (!string.IsNullOrEmpty(pageToken));
        if (repeats > 0)
            _log.LogWarning("Gmail listed {Repeats} contact(s) more than once across {Pages} page(s); kept one copy of each ({Count} contacts)",
                repeats, pageNo, people.Count);
        return people.Values.ToList();
    }

    private async Task LoadGroupsAsync(CancellationToken ct)
    {
        var svc = await ServiceAsync(ct).ConfigureAwait(false);
        var byName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var byGroup = new Dictionary<string, string>(StringComparer.Ordinal);
        string? pageToken = null;
        do
        {
            var req = svc.ContactGroups.List();
            req.PageSize = PageSize;
            req.PageToken = pageToken;
            req.GroupFields = "name,groupType";
            var page = await Call("List Gmail labels", req.ExecuteAsync, ct).ConfigureAwait(false);
            foreach (var g in page.ContactGroups ?? [])
            {
                if (g.GroupType != "USER_CONTACT_GROUP" || g.Name is null) continue;
                byName.TryAdd(g.Name, g.ResourceName);
                byGroup[g.ResourceName] = g.Name;
            }
            pageToken = page.NextPageToken;
        } while (!string.IsNullOrEmpty(pageToken));
        _groupByName = byName;
        _nameByGroup = byGroup;
    }

    public async Task PrepareLabelsAsync(IReadOnlyCollection<string> desiredLabels, IReadOnlyCollection<string> ownedLabels, CancellationToken ct)
    {
        var svc = await ServiceAsync(ct).ConfigureAwait(false);
        await LoadGroupsAsync(ct).ConfigureAwait(false);

        foreach (var label in desiredLabels.Append(ManagedLabel).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (ReservedLabels.Contains(label) || _groupByName.ContainsKey(label)) continue;
            var created = await Call($"Create label '{label}'",
                c => svc.ContactGroups.Create(new CreateContactGroupRequest { ContactGroup = new ContactGroup { Name = label } }).ExecuteAsync(c),
                ct).ConfigureAwait(false);
            _groupByName[label] = created.ResourceName;
            _nameByGroup[created.ResourceName] = label;
            _labelsCreatedUtc = DateTimeOffset.UtcNow;
            _log.LogInformation("Created Gmail label {Label}", label);
        }

        _ownedGroups = ownedLabels.Append(ManagedLabel)
            .Where(_groupByName.ContainsKey)
            .Select(l => _groupByName[l])
            .ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>
    /// Labels for a managed contact: keep every membership we don't own (starred, the user's own labels),
    /// then add "From Outlook" and the contact's folder/category labels.
    /// </summary>
    private List<Membership> MembershipsFor(Contact desired, Person? existing)
    {
        var result = new List<Membership>();
        foreach (var m in existing?.Memberships ?? [])
        {
            var group = m.ContactGroupMembership?.ContactGroupResourceName;
            if (group is null || !_ownedGroups.Contains(group))
                result.Add(new Membership { ContactGroupMembership = m.ContactGroupMembership, DomainMembership = m.DomainMembership });
        }

        void Add(string resource)
        {
            if (!result.Any(m => m.ContactGroupMembership?.ContactGroupResourceName == resource))
                result.Add(PersonMapper.GroupMembership(resource));
        }

        Add(PersonMapper.MyContactsGroup);
        if (_groupByName.TryGetValue(ManagedLabel, out var managed)) Add(managed);
        foreach (var label in desired.Labels)
        {
            if (ReservedLabels.Contains(label)) continue;
            if (_groupByName.TryGetValue(label, out var g)) Add(g);
            else _log.LogWarning("Label {Label} doesn't exist in Gmail; skipping it for {Contact}", label, desired.BestName);
        }
        return result;
    }

    public async Task<IReadOnlyList<TargetContact>> CreateAsync(IReadOnlyList<CreateOp> ops, CancellationToken ct)
    {
        if (ops.Count == 0) return [];
        var svc = await ServiceAsync(ct).ConfigureAwait(false);
        var request = new BatchCreateContactsRequest
        {
            Contacts = ops.Select(o => new ContactToCreate { ContactPerson = PersonMapper.ToPerson(o.Desired, o.Hash, MembershipsFor(o.Desired, null)) }).ToList(),
            ReadMask = PersonMapper.ReadMask,
        };
        // No retry on network errors: if Google applied the batch and only the response was lost, a retry
        // would duplicate it. (The next run would remove duplicates by marker anyway, but avoid the churn.)
        var response = await Call("Create Gmail contacts", c => svc.People.BatchCreateContacts(request).ExecuteAsync(c), ct, retryNetworkErrors: false, retryNotFound: LabelsJustCreated).ConfigureAwait(false);
        return (response.CreatedPeople ?? []).Where(r => r.Person is not null).Select(r => PersonMapper.ToTarget(r.Person, _nameByGroup)).ToList();
    }

    public async Task<IReadOnlyList<TargetContact>> UpdateAsync(IReadOnlyList<UpdateOp> ops, CancellationToken ct)
    {
        if (ops.Count == 0) return [];
        var svc = await ServiceAsync(ct).ConfigureAwait(false);
        var contacts = new Dictionary<string, Person>(StringComparer.Ordinal);
        foreach (var op in ops)
        {
            _lastRead.TryGetValue(op.Existing.ResourceName, out var existing);
            var person = PersonMapper.ToPerson(op.Desired, op.Hash, MembershipsFor(op.Desired, existing));
            person.ETag = op.Existing.Etag;
            contacts[op.Existing.ResourceName] = person;
        }
        var request = new BatchUpdateContactsRequest
        {
            Contacts = contacts,
            UpdateMask = PersonMapper.OwnedFields,
            ReadMask = PersonMapper.ReadMask,
        };
        var response = await Call("Update Gmail contacts", c => svc.People.BatchUpdateContacts(request).ExecuteAsync(c), ct, retryNotFound: LabelsJustCreated).ConfigureAwait(false);
        return (response.UpdateResult ?? new Dictionary<string, PersonResponse>())
            .Values
            .Where(r => r.Person is not null)
            .Select(r => PersonMapper.ToTarget(r.Person, _nameByGroup))
            .ToList();
    }

    public async Task UnlinkAsync(IReadOnlyList<TargetContact> contacts, CancellationToken ct)
    {
        if (contacts.Count == 0) return;
        var svc = await ServiceAsync(ct).ConfigureAwait(false);
        var people = new Dictionary<string, Person>(StringComparer.Ordinal);
        foreach (var t in contacts)
        {
            _lastRead.TryGetValue(t.ResourceName, out var existing);
            people[t.ResourceName] = new Person
            {
                ETag = t.Etag,
                ClientData = [],
                // Keep the user's own labels and the star; drop "From Outlook" and the folder/category labels we manage.
                Memberships = (existing?.Memberships ?? [])
                    .Where(m => m.ContactGroupMembership?.ContactGroupResourceName is not { } g || !_ownedGroups.Contains(g))
                    .Select(m => new Membership { ContactGroupMembership = m.ContactGroupMembership, DomainMembership = m.DomainMembership })
                    .ToList(),
            };
        }
        var request = new BatchUpdateContactsRequest
        {
            Contacts = people,
            UpdateMask = "clientData,memberships",
            ReadMask = PersonMapper.ReadMask,
        };
        await Call("Unlink Gmail contacts", c => svc.People.BatchUpdateContacts(request).ExecuteAsync(c), ct).ConfigureAwait(false);
    }

    public async Task ReplaceDetailsAsync(TargetContact existing, Contact details, CancellationToken ct)
    {
        var svc = await ServiceAsync(ct).ConfigureAwait(false);
        var current = await Call("Read Gmail contact", c =>
        {
            var get = svc.People.Get(existing.ResourceName);
            get.PersonFields = PersonMapper.ReadMask;
            return get.ExecuteAsync(c);
        }, ct).ConfigureAwait(false);

        var person = PersonMapper.ToPerson(details, hash: "", memberships: []);
        person.ClientData = null;
        person.Memberships = null;
        person.ETag = current.ETag;
        await Call("Update Gmail contact", c =>
        {
            var update = svc.People.UpdateContact(person, existing.ResourceName);
            update.UpdatePersonFields = PersonMapper.DetailFields;
            update.PersonFields = PersonMapper.ReadMask;
            return update.ExecuteAsync(c);
        }, ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(IReadOnlyList<TargetContact> contacts, bool userApprovedGmailOnly, CancellationToken ct)
    {
        if (contacts.Count == 0) return;
        var unmanaged = contacts.Where(c => !c.IsManaged).ToList();
        if (unmanaged.Count > 0 && !userApprovedGmailOnly)
            throw new InvalidOperationException($"Refusing to delete {unmanaged.Count} Gmail contact(s) that weren't created by ContactSync.");

        var svc = await ServiceAsync(ct).ConfigureAwait(false);
        var request = new BatchDeleteContactsRequest { ResourceNames = contacts.Select(c => c.ResourceName).ToList() };
        await Call("Delete Gmail contacts", c => svc.People.BatchDeleteContacts(request).ExecuteAsync(c), ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<string>> ExportBackupAsync(string directory, CancellationToken ct)
    {
        await LoadGroupsAsync(ct).ConfigureAwait(false);
        var people = await ListPeopleAsync(PersonMapper.BackupMask, ct).ConfigureAwait(false);
        var account = await GetAccountAsync(ct).ConfigureAwait(false);

        var jsonPath = Path.Combine(directory, "google-contacts.json");
        var payload = new
        {
            exportedUtc = DateTimeOffset.UtcNow,
            account = account.DisplayName,
            labels = _nameByGroup,
            people,
        };
        await File.WriteAllTextAsync(jsonPath, NewtonsoftJsonSerializer.Instance.Serialize(payload), ct).ConfigureAwait(false);

        var vcfPath = Path.Combine(directory, "google-contacts.vcf");
        await File.WriteAllTextAsync(vcfPath, VCardWriter.Write(people.Select(p => PersonMapper.ToContact(p, _nameByGroup))), ct).ConfigureAwait(false);

        _log.LogInformation("Backed up {Count} Gmail contacts", people.Count);
        return [jsonPath, vcfPath];
    }

    private bool LabelsJustCreated => _labelsCreatedUtc is { } t && DateTimeOffset.UtcNow - t < NewLabelSettleTime;

    // retryNotFound is safe for batch writes: a 404 rejects the whole request, so nothing was written.
    private Task<T> Call<T>(string operation, Func<CancellationToken, Task<T>> action, CancellationToken ct,
        bool retryNetworkErrors = true, bool retryNotFound = false) =>
        TranslateAuthErrors(() => Retry.RunAsync(operation, action, ex => Classify(ex, retryNetworkErrors, retryNotFound), _log, ct));

    private static TimeSpan? Classify(Exception ex, bool retryNetworkErrors, bool retryNotFound) => ex switch
    {
        GoogleApiException { HttpStatusCode: HttpStatusCode.NotFound } when retryNotFound => TimeSpan.Zero,
        GoogleApiException { HttpStatusCode: HttpStatusCode.TooManyRequests } => TimeSpan.FromSeconds(30),
        GoogleApiException { HttpStatusCode: HttpStatusCode.InternalServerError or HttpStatusCode.BadGateway
            or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout } => TimeSpan.Zero,
        _ when retryNetworkErrors && Retry.IsNetworkError(ex) => TimeSpan.Zero,
        _ => null,
    };

    private static async Task<T> TranslateAuthErrors<T>(Func<Task<T>> action)
    {
        try
        {
            return await action().ConfigureAwait(false);
        }
        catch (TokenResponseException ex) when (GoogleAuth.IsRevoked(ex))
        {
            throw new ReconnectRequiredException(AccountKind.Google, "Google access was revoked or has expired. Please reconnect.", ex);
        }
        catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.Unauthorized)
        {
            throw new ReconnectRequiredException(AccountKind.Google, "Google rejected the sign-in. Please reconnect.", ex);
        }
        catch (GoogleApiException ex) when (ex.HttpStatusCode == HttpStatusCode.Forbidden
                                            && ex.Message.Contains("insufficient", StringComparison.OrdinalIgnoreCase))
        {
            throw new ReconnectRequiredException(AccountKind.Google, "ContactSync doesn't have permission to manage Google contacts. Please reconnect and allow contacts access.", ex);
        }
    }
}
