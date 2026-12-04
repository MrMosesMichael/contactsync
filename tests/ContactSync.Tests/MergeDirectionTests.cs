using ContactSync.Core.Abstractions;
using ContactSync.Core.Engine;
using ContactSync.Core.Infrastructure;
using ContactSync.Core.Matching;
using ContactSync.Core.Model;
using ContactSync.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using static ContactSync.Tests.TestData;

namespace ContactSync.Tests;

/// <summary>Duplicate merges that keep Outlook's details, Gmail's, or both, in each sync direction.</summary>
public sealed class MergeDirectionTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "contactsync-tests", Guid.NewGuid().ToString("N"));
    private readonly AppPaths _paths;
    private readonly SqliteStateStore _state;
    private readonly FakeSource _outlook = new();
    private readonly FakeTarget _gmail = new();
    private readonly AppSettings _settings = new();

    public MergeDirectionTests()
    {
        _paths = new AppPaths(_root).EnsureCreated();
        _state = new SqliteStateStore(_paths.StateDb);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private SyncEngine Engine() => new(_outlook, _gmail, _state, _settings, _paths, NullLogger<SyncEngine>.Instance);

    /// <summary>Outlook "Ann Lee" at Acme with a work phone; Gmail "Ann Lee" with a mobile, a nickname and a label.</summary>
    private void SamePersonBothSides()
    {
        _outlook.Contacts.Add(Person("o1", "Ann", "Lee", email: "ann@acme.com") with
        {
            Company = "Acme",
            Phones = [new("555 010 1111", PhoneKind.Work)],
            Categories = ["Clients"],
        });
        _gmail.People.Add(GmailOnly("people/1", "Ann", "Lee") with
        {
            Data = Person("people/1", "Ann", "Lee", email: "ann@acme.com") with
            {
                Company = "Old Co",
                Nickname = "Annie",
                Phones = [new("555 010 2222", PhoneKind.Mobile)],
                Categories = ["Friends"],
            },
        });
    }

    private async Task<SyncResult> MergeAndSync(MatchDecisionKind kind)
    {
        var dup = Assert.Single((await Engine().RunAsync(new SyncRequest(SyncMode.DryRun), default)).Duplicates);
        var r = await DuplicateResolver.ApplyAsync(_outlook, _gmail, _state, [new ReviewChoice(dup, kind)], _settings.Sync, NullLogger.Instance, default);
        Assert.Equal(1, r.Merged);
        return await Engine().RunAsync(new SyncRequest(SyncMode.Apply, ApproveFirstSync: true), default);
    }

    private Contact Outlook => _outlook.Contacts.Single();
    private TargetContact Gmail => _gmail.People.Single();

    [Fact]
    public void Combine_keeps_everything_and_the_primary_side_wins_single_details()
    {
        var a = Person("a", "Ann", "Lee", email: "ann@x.com", phone: "111") with { Company = "Acme", Notes = "met at expo" };
        var b = Person("b", "Annie", "Lee", email: "ANN@x.com", phone: "222") with { Company = "Old Co", Nickname = "Nan", Notes = "likes golf" };
        var c = ContactMerge.Combine(a, b);
        Assert.Equal("Ann", c.GivenName);
        Assert.Equal("Acme", c.Company);
        Assert.Equal("Nan", c.Nickname);
        Assert.Equal(["ann@x.com"], c.Emails.Select(e => e.Address));
        Assert.Equal(["111", "222"], c.Phones.Select(p => p.Number));
        Assert.Equal("met at expo\n\nlikes golf", c.Notes);
    }

    [Fact]
    public async Task Outlook_to_gmail_keep_outlooks_writes_nothing_until_the_sync()
    {
        SamePersonBothSides();
        await MergeAndSync(MatchDecisionKind.KeepOutlook);
        Assert.Equal(0, _outlook.Writes);
        Assert.Equal("Acme", Gmail.Data.Company);
        Assert.Equal(["555 010 1111"], Gmail.Data.Phones.Select(p => p.Number));
    }

    [Fact]
    public async Task Outlook_to_gmail_keep_gmails_updates_outlook_first()
    {
        SamePersonBothSides();
        await MergeAndSync(MatchDecisionKind.KeepGmail);
        Assert.Equal("Old Co", Outlook.Company);
        Assert.Equal(["555 010 2222"], Outlook.Phones.Select(p => p.Number));
        Assert.Equal(["Clients"], Outlook.Categories); // Outlook keeps its own categories
        Assert.Equal("Old Co", Gmail.Data.Company);
        Assert.Equal("o1", Gmail.ManagedSourceId);
    }

    [Fact]
    public async Task Outlook_to_gmail_combine_gives_both_sides_everything()
    {
        SamePersonBothSides();
        await MergeAndSync(MatchDecisionKind.Combine);
        Assert.Equal("Acme", Outlook.Company);                // Outlook is the master: its details win
        Assert.Equal("Annie", Outlook.Nickname);              // filled in from Gmail
        Assert.Equal(["555 010 1111", "555 010 2222"], Outlook.Phones.Select(p => p.Number).Order());
        Assert.Equal(Outlook.Phones.Select(p => p.Number).Order(), Gmail.Data.Phones.Select(p => p.Number).Order());
        Assert.Equal(SyncOutcome.NoChanges, (await Engine().RunAsync(new SyncRequest(SyncMode.Apply), default)).Outcome);
    }

    [Fact]
    public async Task Gmail_to_outlook_keep_outlooks_updates_gmail_and_keeps_its_labels()
    {
        _settings.Sync.Direction = SyncDirection.GmailToOutlook;
        SamePersonBothSides();
        await MergeAndSync(MatchDecisionKind.KeepOutlook);
        Assert.Equal("Acme", Gmail.Data.Company);
        Assert.Equal(["Friends"], Gmail.Data.Categories);
        Assert.Equal(("people/1", "Acme"), (Outlook.LinkedId, Outlook.Company));
        Assert.Equal(["Friends"], Outlook.Categories); // Gmail is the master, so its labels become the categories
    }

    [Fact]
    public async Task Gmail_to_outlook_default_merge_keeps_gmails_details()
    {
        _settings.Sync.Direction = SyncDirection.GmailToOutlook;
        SamePersonBothSides();
        await MergeAndSync(MatchDecisionKind.Merge);
        Assert.Equal(0, _gmail.Writes);
        Assert.Equal("Old Co", Outlook.Company);
        Assert.Equal("Annie", Outlook.Nickname);
    }

    [Fact]
    public async Task A_failed_write_leaves_the_pair_undecided()
    {
        SamePersonBothSides();
        var dup = Assert.Single((await Engine().RunAsync(new SyncRequest(SyncMode.DryRun), default)).Duplicates);
        var r = await DuplicateResolver.ApplyAsync(new FailingSource(), _gmail, _state, [new ReviewChoice(dup, MatchDecisionKind.KeepGmail)], _settings.Sync, NullLogger.Instance, default);
        Assert.Single(r.Failed);
        Assert.Empty(_state.GetMatchDecisions());
    }

    private sealed class FailingSource : IWritableContactSource
    {
        public Task<AccountInfo> GetAccountAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<Contact>> ReadAllAsync(CancellationToken ct) => throw new NotSupportedException();
        public Task<Contact> CreateAsync(Contact desired, string? linkedId, string? folderId, CancellationToken ct) => throw new IOException("offline");
        public Task<Contact> UpdateAsync(string existingId, Contact desired, string? linkedId, CancellationToken ct) => throw new IOException("offline");
        public Task SetLinkAsync(string existingId, string? linkedId, CancellationToken ct) => throw new IOException("offline");
        public Task DeleteAsync(string existingId, CancellationToken ct) => throw new IOException("offline");
    }
}
