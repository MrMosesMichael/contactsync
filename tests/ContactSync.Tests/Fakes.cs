using ContactSync.Core.Abstractions;
using ContactSync.Core.Model;
using ContactSync.Core.Planning;

namespace ContactSync.Tests;

/// <summary>In-memory Outlook. Writes store the contact fitted to Outlook's slots, like Graph does.</summary>
internal sealed class FakeSource : IWritableContactSource
{
    private int _next;
    public List<Contact> Contacts { get; } = [];
    public int Writes { get; private set; }

    public Task<AccountInfo> GetAccountAsync(CancellationToken ct) => Task.FromResult(new AccountInfo("ms-1", "him@company.com"));
    public Task<IReadOnlyList<Contact>> ReadAllAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Contact>>(Contacts.ToList());

    public Task<Contact> CreateAsync(Contact desired, string? linkedId, string? folderId, CancellationToken ct)
    {
        Writes++;
        var c = OutlookShape.Project(desired) with { SourceId = $"o-new{_next++}", LinkedId = linkedId, FolderId = folderId, FolderPath = null };
        Contacts.Add(c);
        return Task.FromResult(c);
    }

    public Task<Contact> UpdateAsync(string existingId, Contact desired, string? linkedId, CancellationToken ct)
    {
        Writes++;
        var i = Contacts.FindIndex(c => c.SourceId == existingId);
        var c = OutlookShape.Project(desired) with { SourceId = existingId, LinkedId = linkedId, FolderId = Contacts[i].FolderId, FolderPath = Contacts[i].FolderPath };
        Contacts[i] = c;
        return Task.FromResult(c);
    }

    public Task SetLinkAsync(string existingId, string? linkedId, CancellationToken ct)
    {
        Writes++;
        var i = Contacts.FindIndex(c => c.SourceId == existingId);
        Contacts[i] = Contacts[i] with { LinkedId = linkedId };
        return Task.CompletedTask;
    }

    public Task DeleteAsync(string existingId, CancellationToken ct)
    {
        Writes++;
        Contacts.RemoveAll(c => c.SourceId == existingId);
        return Task.CompletedTask;
    }
}

internal sealed class FakeTarget : IContactTarget
{
    private int _next;
    public List<TargetContact> People { get; } = [];
    public AccountInfo Account { get; set; } = new("g-1", "him@gmail.com");
    public int BackupCount { get; private set; }
    public List<string> PreparedLabels { get; } = [];
    public int Writes { get; private set; }
    public int MaxBatchSize => 25;

    public Task<AccountInfo> GetAccountAsync(CancellationToken ct) => Task.FromResult(Account);
    public Task<IReadOnlyList<TargetContact>> ReadAllAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<TargetContact>>(People.ToList());

    public Task<IReadOnlyList<string>> ExportBackupAsync(string directory, CancellationToken ct)
    {
        BackupCount++;
        var f = Path.Combine(directory, "backup.json");
        File.WriteAllText(f, "[]");
        return Task.FromResult<IReadOnlyList<string>>([f]);
    }

    public Task PrepareLabelsAsync(IReadOnlyCollection<string> desiredLabels, IReadOnlyCollection<string> ownedLabels, CancellationToken ct)
    {
        PreparedLabels.AddRange(desiredLabels);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<TargetContact>> CreateAsync(IReadOnlyList<CreateOp> ops, CancellationToken ct)
    {
        Writes += ops.Count;
        var created = ops.Select(o => new TargetContact($"people/n{_next++}", $"e{_next}", o.Desired.SourceId, o.Hash, o.Desired)).ToList();
        People.AddRange(created);
        return Task.FromResult<IReadOnlyList<TargetContact>>(created);
    }

    public Task<IReadOnlyList<TargetContact>> UpdateAsync(IReadOnlyList<UpdateOp> ops, CancellationToken ct)
    {
        Writes += ops.Count;
        var updated = new List<TargetContact>();
        foreach (var o in ops)
        {
            People.RemoveAll(p => p.ResourceName == o.Existing.ResourceName);
            var t = o.Existing with { ManagedSourceId = o.Desired.SourceId, ManagedHash = o.Hash, Etag = $"e{_next++}", Data = o.Desired with { SourceId = o.Existing.ResourceName } };
            People.Add(t);
            updated.Add(t);
        }
        return Task.FromResult<IReadOnlyList<TargetContact>>(updated);
    }

    public Task DeleteAsync(IReadOnlyList<TargetContact> contacts, bool userApprovedGmailOnly, CancellationToken ct)
    {
        Writes += contacts.Count;
        if (!userApprovedGmailOnly) Assert.All(contacts, c => Assert.True(c.IsManaged));
        People.RemoveAll(p => contacts.Any(c => c.ResourceName == p.ResourceName));
        return Task.CompletedTask;
    }

    public Task ReplaceDetailsAsync(TargetContact existing, Contact details, CancellationToken ct)
    {
        Writes++;
        var i = People.FindIndex(p => p.ResourceName == existing.ResourceName);
        var labels = People[i].Data.Categories;
        People[i] = People[i] with { Data = details with { SourceId = existing.ResourceName, Categories = labels, FolderPath = null } };
        return Task.CompletedTask;
    }

    public Task UnlinkAsync(IReadOnlyList<TargetContact> contacts, CancellationToken ct)
    {
        Writes += contacts.Count;
        foreach (var c in contacts)
        {
            var i = People.FindIndex(p => p.ResourceName == c.ResourceName);
            People[i] = People[i] with { ManagedSourceId = null, ManagedHash = null };
        }
        return Task.CompletedTask;
    }
}
