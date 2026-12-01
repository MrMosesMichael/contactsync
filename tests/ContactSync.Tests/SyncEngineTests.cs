using ContactSync.Core.Abstractions;
using ContactSync.Core.Engine;
using ContactSync.Core.Infrastructure;
using ContactSync.Core.Matching;
using ContactSync.Core.Model;
using ContactSync.Core.Planning;
using ContactSync.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using static ContactSync.Tests.TestData;

namespace ContactSync.Tests;

public sealed class SyncEngineTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "contactsync-tests", Guid.NewGuid().ToString("N"));
    private readonly AppPaths _paths;
    private readonly SqliteStateStore _state;
    private readonly FakeSource _source = new();
    private readonly FakeTarget _target = new();

    public SyncEngineTests()
    {
        _paths = new AppPaths(_root).EnsureCreated();
        _state = new SqliteStateStore(_paths.StateDb);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private SyncEngine Engine() => new(_source, _target, _state, new AppSettings(), _paths, NullLogger<SyncEngine>.Instance);

    [Fact]
    public async Task Dry_run_writes_report_and_changes_nothing()
    {
        _source.Contacts.Add(Person("o1", "Ann", "Lee"));
        var r = await Engine().RunAsync(new SyncRequest(SyncMode.DryRun), default);
        Assert.Equal(SyncOutcome.DryRun, r.Outcome);
        Assert.True(File.Exists(r.ReportPath));
        Assert.Empty(_target.People);
        Assert.Null(_state.GetValue(StateKeys.GoogleAccountId)); // dry run doesn't bind accounts
    }

    [Fact]
    public async Task First_apply_requires_approval()
    {
        _source.Contacts.Add(Person("o1", "Ann", "Lee"));
        var r = await Engine().RunAsync(new SyncRequest(SyncMode.Apply), default);
        Assert.Equal(SyncOutcome.NeedsFirstSyncApproval, r.Outcome);
        Assert.Empty(_target.People);
    }

    [Fact]
    public async Task Approved_first_sync_backs_up_creates_and_links()
    {
        _source.Contacts.Add(Person("o1", "Ann", "Lee", folder: "Family"));
        _target.People.Add(GmailOnly("people/g1", "Existing", "Friend"));

        var r = await Engine().RunAsync(new SyncRequest(SyncMode.Apply, ApproveFirstSync: true), default);

        Assert.Equal(SyncOutcome.Applied, r.Outcome);
        Assert.NotEmpty(r.BackupFiles);
        Assert.Equal(1, _target.BackupCount);
        Assert.Equal(2, _target.People.Count);
        Assert.Contains("Family", _target.PreparedLabels);
        Assert.Equal("true", _state.GetValue(StateKeys.FirstSyncApproved));
        Assert.Single(_state.GetLinks());

        // Second run: nothing to do, no approval needed.
        var r2 = await Engine().RunAsync(new SyncRequest(SyncMode.Apply), default);
        Assert.Equal(SyncOutcome.NoChanges, r2.Outcome);
    }

    [Fact]
    public async Task Different_google_account_stops_the_run()
    {
        _source.Contacts.Add(Person("o1", "Ann", "Lee"));
        await Engine().RunAsync(new SyncRequest(SyncMode.Apply, ApproveFirstSync: true), default);

        _target.Account = new AccountInfo("someone-else", "other@gmail.com");
        var ex = await Assert.ThrowsAsync<AccountMismatchException>(() => Engine().RunAsync(new SyncRequest(SyncMode.Apply), default));
        Assert.Equal(AccountKind.Google, ex.Account);
        Assert.Equal("Failed", _state.GetRecentRuns(1)[0].Outcome);
    }

    [Fact]
    public async Task Held_plan_writes_nothing()
    {
        for (var i = 0; i < 100; i++) _source.Contacts.Add(Person($"o{i}", "P", $"{i}"));
        await Engine().RunAsync(new SyncRequest(SyncMode.Apply, ApproveFirstSync: true), default);
        Assert.Equal(100, _target.People.Count);

        _source.Contacts.RemoveRange(0, 50);
        var r = await Engine().RunAsync(new SyncRequest(SyncMode.Apply), default);
        Assert.Equal(SyncOutcome.Held, r.Outcome);
        Assert.Equal(100, _target.People.Count);
    }

    [Fact]
    public async Task Lost_local_state_does_not_duplicate_contacts()
    {
        _source.Contacts.Add(Person("o1", "Ann", "Lee"));
        await Engine().RunAsync(new SyncRequest(SyncMode.Apply, ApproveFirstSync: true), default);
        _state.ClearLinks();

        var r = await Engine().RunAsync(new SyncRequest(SyncMode.Apply), default);
        Assert.Equal(SyncOutcome.NoChanges, r.Outcome);
        Assert.Single(_target.People);
        Assert.Single(_state.GetLinks()); // healed from the Gmail markers
    }

    [Fact]
    public async Task Merging_before_the_first_sync_adopts_the_existing_gmail_contact()
    {
        _source.Contacts.Add(Person("o1", "Robert", "Lee", email: "rob@example.com", phone: "555-010-1234"));
        _target.People.Add(GmailOnly("people/g1", "Bob", "Lee", phone: "+1 (555) 010-1234") with
        {
            Data = Person("people/g1", "Bob", "Lee", phone: "+1 (555) 010-1234") with { Phones = [new("+1 (555) 010-1234", PhoneKind.Mobile), new("555-999-0000", PhoneKind.Home)] },
        });
        _target.People.Add(GmailOnly("people/g2", "Someone", "Else"));

        var preview = await Engine().RunAsync(new SyncRequest(SyncMode.DryRun), default);
        var dup = Assert.Single(preview.Duplicates);
        Assert.Equal(MatchStrength.Likely, dup.Strength);
        Assert.False(dup.AlreadyInGmail);
        Assert.Equal("555-999-0000", Assert.Single(dup.Additions.Phones).Number);

        var resolved = await DuplicateResolver.ApplyAsync(_source, _state, [new ReviewChoice(dup, MatchDecisionKind.Merge)], null, NullLogger.Instance, default);
        Assert.Equal(1, resolved.Merged);
        Assert.Contains(_source.Contacts[0].Phones, p => p.Number == "555-999-0000"); // copied into Outlook first

        var after = await Engine().RunAsync(new SyncRequest(SyncMode.DryRun), default);
        Assert.Empty(after.Duplicates);
        Assert.Empty(after.Plan.Creates);
        Assert.Equal(UpdateReason.Adopted, Assert.Single(after.Plan.Updates).Reason);

        var r = await Engine().RunAsync(new SyncRequest(SyncMode.Apply, ApproveFirstSync: true), default);
        Assert.Equal(SyncOutcome.Applied, r.Outcome);
        Assert.Equal(2, _target.People.Count); // adopted, not duplicated; the unrelated contact is untouched
        var adopted = _target.People.Single(p => p.ResourceName == "people/g1");
        Assert.Equal("o1", adopted.ManagedSourceId);
        Assert.Equal("Robert", adopted.Data.GivenName);
        Assert.Empty(_state.GetMatchDecisions()); // done
        Assert.Equal(1, _target.BackupCount);

        var again = await Engine().RunAsync(new SyncRequest(SyncMode.Apply), default);
        Assert.Equal(SyncOutcome.NoChanges, again.Outcome);
    }

    [Fact]
    public async Task Merging_into_an_already_synced_contact_removes_the_gmail_duplicate()
    {
        _source.Contacts.Add(Person("o1", "Ann", "Lee", email: "ann@example.com"));
        await Engine().RunAsync(new SyncRequest(SyncMode.Apply, ApproveFirstSync: true), default);
        _target.People.Add(GmailOnly("people/g9", "Ann", "Lee") with { Data = Person("people/g9", "Ann", "Lee", email: "ANN@example.com", phone: "555 222 3333") });

        var r1 = await Engine().RunAsync(new SyncRequest(SyncMode.Apply), default);
        var dup = Assert.Single(r1.Duplicates);
        Assert.True(dup.AlreadyInGmail);

        await DuplicateResolver.ApplyAsync(_source, _state, [new ReviewChoice(dup, MatchDecisionKind.Merge)], null, NullLogger.Instance, default);
        var r2 = await Engine().RunAsync(new SyncRequest(SyncMode.Apply), default);

        Assert.Equal(SyncOutcome.Applied, r2.Outcome);
        Assert.Equal(DeleteReason.MergedIntoOutlook, Assert.Single(r2.Plan.Deletes).Reason);
        var only = Assert.Single(_target.People);
        Assert.True(only.IsManaged);
        Assert.Contains(only.Data.Phones, p => p.Number == "555 222 3333"); // came back via Outlook
    }

    [Fact]
    public async Task Not_a_duplicate_is_remembered()
    {
        _source.Contacts.Add(Person("o1", "Ann", "Lee", email: "ann@example.com"));
        _target.People.Add(GmailOnly("people/g1", "Ann", "Lee", phone: "555 222 3333"));
        var dup = Assert.Single((await Engine().RunAsync(new SyncRequest(SyncMode.DryRun), default)).Duplicates);

        await DuplicateResolver.ApplyAsync(_source, _state, [new ReviewChoice(dup, MatchDecisionKind.NotDuplicate)], null, NullLogger.Instance, default);

        var r = await Engine().RunAsync(new SyncRequest(SyncMode.DryRun), default);
        Assert.Empty(r.Duplicates);
        Assert.Single(r.Plan.Creates);
        Assert.Equal(1, r.Plan.GmailOnlyCount);
    }

    private sealed class FakeSource : IContactSource
    {
        public List<Contact> Contacts { get; } = [];
        public Task<AccountInfo> GetAccountAsync(CancellationToken ct) => Task.FromResult(new AccountInfo("ms-1", "him@company.com"));
        public Task<IReadOnlyList<Contact>> ReadAllAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Contact>>(Contacts.ToList());

        public Task AddDetailsAsync(string sourceId, ContactAdditions additions, CancellationToken ct)
        {
            var i = Contacts.FindIndex(c => c.SourceId == sourceId);
            var remaining = additions.Except(Contacts[i]);
            if (!remaining.IsEmpty)
                Contacts[i] = ContactNormalizer.Normalize(OutlookPlacement.Plan(OutlookPlacement.SlotsOf(Contacts[i]), remaining, DateTimeOffset.Now).ApplyTo(Contacts[i]));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeTarget : IContactTarget
    {
        private int _next;
        public List<TargetContact> People { get; } = [];
        public AccountInfo Account { get; set; } = new("g-1", "him@gmail.com");
        public int BackupCount { get; private set; }
        public List<string> PreparedLabels { get; } = [];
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
            var created = ops.Select(o => new TargetContact($"people/n{_next++}", $"e{_next}", o.Desired.SourceId, o.Hash, o.Desired)).ToList();
            People.AddRange(created);
            return Task.FromResult<IReadOnlyList<TargetContact>>(created);
        }

        public Task<IReadOnlyList<TargetContact>> UpdateAsync(IReadOnlyList<UpdateOp> ops, CancellationToken ct)
        {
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
            if (!userApprovedGmailOnly) Assert.All(contacts, c => Assert.True(c.IsManaged));
            People.RemoveAll(p => contacts.Any(c => c.ResourceName == p.ResourceName));
            return Task.CompletedTask;
        }
    }
}
