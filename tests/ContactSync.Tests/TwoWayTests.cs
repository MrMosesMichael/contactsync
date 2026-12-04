using ContactSync.Core.Engine;
using ContactSync.Core.Infrastructure;
using ContactSync.Core.Matching;
using ContactSync.Core.Model;
using ContactSync.Core.Planning;
using ContactSync.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using static ContactSync.Tests.TestData;

namespace ContactSync.Tests;

public sealed class TwoWayTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "contactsync-tests", Guid.NewGuid().ToString("N"));
    private readonly AppPaths _paths;
    private readonly SqliteStateStore _state;
    private readonly FakeSource _outlook = new();
    private readonly FakeTarget _gmail = new();
    private readonly AppSettings _settings = new();

    public TwoWayTests()
    {
        _paths = new AppPaths(_root).EnsureCreated();
        _state = new SqliteStateStore(_paths.StateDb);
        _settings.Sync.Direction = SyncDirection.TwoWay;
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private Task<SyncResult> Run(SyncMode mode = SyncMode.Apply, bool approve = true, bool allowDeletes = false) =>
        new SyncEngine(_outlook, _gmail, _state, _settings, _paths, NullLogger<SyncEngine>.Instance)
            .RunAsync(new SyncRequest(mode, AllowLargeDeletes: allowDeletes, ApproveFirstSync: approve), default);

    private async Task AssertSettled()
    {
        var (o, g) = (_outlook.Writes, _gmail.Writes);
        Assert.Equal(SyncOutcome.NoChanges, (await Run()).Outcome);
        Assert.Equal((o, g), (_outlook.Writes, _gmail.Writes));
    }

    private Contact O(string given) => _outlook.Contacts.Single(c => c.GivenName == given);
    private TargetContact Gm(string given) => _gmail.People.Single(p => p.Data.GivenName == given);

    private void EditOutlook(string given, Func<Contact, Contact> edit)
    {
        var i = _outlook.Contacts.FindIndex(c => c.GivenName == given);
        _outlook.Contacts[i] = edit(_outlook.Contacts[i]);
    }

    private void EditGmail(string given, Func<Contact, Contact> edit)
    {
        var i = _gmail.People.FindIndex(p => p.Data.GivenName == given);
        _gmail.People[i] = _gmail.People[i] with { Data = edit(_gmail.People[i].Data) };
    }

    /// <summary>Ann starts in Outlook, Bob in Gmail; after the first sync both are on both sides.</summary>
    private async Task Synced()
    {
        _outlook.Contacts.Add(Person("o1", "Ann", "Lee", email: "ann@x.com", phone: "555 010 1111"));
        _gmail.People.Add(GmailOnly("people/1", "Bob", "Hall", phone: "555 010 2222"));
        Assert.Equal(SyncOutcome.Applied, (await Run()).Outcome);
    }

    [Fact]
    public async Task First_sync_copies_each_way_and_needs_approval()
    {
        _outlook.Contacts.Add(Person("o1", "Ann", "Lee", email: "ann@x.com"));
        _gmail.People.Add(GmailOnly("people/1", "Bob", "Hall", phone: "555 010 2222"));

        var preview = await Run(SyncMode.DryRun);
        Assert.Single(preview.Plan.Creates);
        Assert.Single(preview.Plan.Outlook.Creates);
        Assert.Equal(SyncOutcome.NeedsFirstSyncApproval, (await Run(approve: false)).Outcome);
        Assert.Equal((0, 0), (_outlook.Writes, _gmail.Writes));

        Assert.Equal(SyncOutcome.Applied, (await Run()).Outcome);
        Assert.Equal(2, _outlook.Contacts.Count);
        Assert.Equal(2, _gmail.People.Count);
        Assert.Equal(Gm("Bob").ResourceName, O("Bob").LinkedId);
        Assert.Equal(O("Bob").SourceId, Gm("Bob").ManagedSourceId);
        Assert.Equal(Gm("Ann").ResourceName, O("Ann").LinkedId);
        Assert.Contains(Directory.GetDirectories(_paths.BackupsDir), d => d.EndsWith("-outlook", StringComparison.Ordinal));
        await AssertSettled();
    }

    [Fact]
    public async Task Edits_flow_both_ways_and_different_details_merge()
    {
        await Synced();
        EditGmail("Ann", c => c with { Company = "Acme" });
        await Run();
        Assert.Equal("Acme", O("Ann").Company);
        await AssertSettled();

        EditOutlook("Bob", c => c with { JobTitle = "Engineer" });
        await Run();
        Assert.Equal("Engineer", Gm("Bob").Data.JobTitle);
        await AssertSettled();

        // Both sides edited, different details: both kept, no conflict.
        EditOutlook("Ann", c => c with { JobTitle = "CEO", Phones = [.. c.Phones, new PhoneNumber("555 010 3333", PhoneKind.Home)] });
        EditGmail("Ann", c => c with { Nickname = "Annie", Emails = [] });
        var r = await Run();
        Assert.Equal(0, r.Plan.ConflictCount);
        foreach (var c in new[] { O("Ann"), Gm("Ann").Data })
        {
            Assert.Equal(("CEO", "Annie"), (c.JobTitle, c.Nickname));
            Assert.Empty(c.Emails);
            Assert.Equal(2, c.Phones.Count);
        }
        await AssertSettled();
    }

    [Theory]
    [InlineData(ConflictRule.PreferOutlook, "From Outlook Inc")]
    [InlineData(ConflictRule.PreferGmail, "From Gmail Inc")]
    public async Task Same_detail_changed_on_both_sides_follows_the_rule(ConflictRule rule, string expected)
    {
        _settings.Sync.Conflicts = rule;
        await Synced();
        _state.SetValue(StateKeys.ApprovedSignature, _settings.Sync.Signature());
        EditOutlook("Ann", c => c with { Company = "From Outlook Inc" });
        EditGmail("Ann", c => c with { Company = "From Gmail Inc" });
        var r = await Run();
        var conflict = Assert.Single(r.Plan.TwoWay.SelectMany(t => t.Conflicts));
        Assert.Equal(("Company", expected), (conflict.Field, conflict.Kept));
        Assert.Equal(expected, O("Ann").Company);
        Assert.Equal(expected, Gm("Ann").Data.Company);
        await AssertSettled();
    }

    [Fact]
    public async Task Newest_edit_wins_per_contact()
    {
        _settings.Sync.Conflicts = ConflictRule.NewestWins;
        await Synced();
        var now = DateTimeOffset.UtcNow;
        EditOutlook("Ann", c => c with { Company = "Older", ModifiedUtc = now.AddMinutes(-5) });
        EditGmail("Ann", c => c with { Company = "Newer", ModifiedUtc = now });
        await Run();
        Assert.Equal("Newer", O("Ann").Company);

        EditOutlook("Ann", c => c with { Company = "Newest", ModifiedUtc = now.AddMinutes(5) });
        EditGmail("Ann", c => c with { Company = "Stale", ModifiedUtc = now.AddMinutes(1) });
        await Run();
        Assert.Equal("Newest", Gm("Ann").Data.Company);
    }

    [Fact]
    public async Task Details_outlook_cannot_hold_stay_in_gmail_when_outlook_edits()
    {
        await Synced();
        EditGmail("Bob", c => c with
        {
            Emails = [new("1@x.com"), new("2@x.com"), new("3@x.com"), new("4@x.com")],
            Birthday = new PartialDate(null, 5, 10),
        });
        await Run();
        Assert.Equal(3, O("Bob").Emails.Count);
        await AssertSettled();

        EditOutlook("Bob", c => c with { Company = "Acme" });
        await Run();
        var bob = Gm("Bob").Data;
        Assert.Equal("Acme", bob.Company);
        Assert.Equal(4, bob.Emails.Count);
        Assert.Equal(new PartialDate(null, 5, 10), bob.Birthday);
        await AssertSettled();
    }

    [Fact]
    public async Task Deletes_propagate_unless_edited_on_the_other_side()
    {
        await Synced();
        _gmail.People.Remove(Gm("Ann"));
        var r = await Run();
        Assert.Equal(DeleteReason.RemovedFromGmail, Assert.Single(r.Plan.Outlook.Deletes).Reason);
        Assert.DoesNotContain(_outlook.Contacts, c => c.GivenName == "Ann");

        _outlook.Contacts.Add(Person("o6", "Dan", "Ray")); // so Outlook isn't empty (that would be held)
        _outlook.Contacts.Remove(O("Bob"));
        await Run();
        Assert.Equal(["Dan"], _gmail.People.Select(p => p.Data.GivenName));

        // Deleted in Outlook but edited in Gmail since: the edit wins, and the contact comes back to Outlook.
        _outlook.Contacts.Add(Person("o5", "Cat", "Moss"));
        await Run();
        _outlook.Contacts.Remove(O("Cat"));
        EditGmail("Cat", c => c with { Company = "Edited" });
        var kept = await Run();
        Assert.Empty(kept.Plan.Deletes);
        Assert.Single(kept.Plan.GmailUnlinks);
        await Run();
        Assert.Equal("Edited", O("Cat").Company);
        await AssertSettled();
    }

    [Fact]
    public async Task Large_deletes_and_empty_sides_are_held()
    {
        for (var i = 0; i < 30; i++) _outlook.Contacts.Add(Person($"o{i}", $"P{i}", "Lee"));
        await Run();
        _gmail.People.RemoveRange(0, 15);
        Assert.Equal(SyncOutcome.Held, (await Run()).Outcome);
        Assert.Equal(30, _outlook.Contacts.Count);

        var gmail = _gmail.People.ToList();
        _gmail.People.Clear();
        Assert.Equal(SyncOutcome.Held, (await Run()).Outcome);
        _gmail.People.AddRange(gmail);

        Assert.Equal(SyncOutcome.Applied, (await Run(allowDeletes: true)).Outcome);
        Assert.Equal(15, _outlook.Contacts.Count);
    }

    [Fact]
    public async Task Possible_duplicates_wait_for_review_then_merge_into_one_pair()
    {
        _outlook.Contacts.Add(Person("o1", "Ann", "Lee", email: "ann@x.com") with { Company = "Acme" });
        _gmail.People.Add(GmailOnly("people/1", "Ann", "Lee") with { Data = Person("people/1", "Ann", "Lee", email: "ann@x.com", phone: "555 010 1111") });

        var r = await Run();
        Assert.Equal(1 + 1, r.Plan.AwaitingReview);
        Assert.Equal((1, 1), (_outlook.Contacts.Count, _gmail.People.Count));
        var dup = Assert.Single(r.Duplicates);

        await DuplicateResolver.ApplyAsync(_outlook, _gmail, _state, [new ReviewChoice(dup, MatchDecisionKind.Merge)], _settings.Sync, NullLogger.Instance, default);
        await Run();
        Assert.Equal((1, 1), (_outlook.Contacts.Count, _gmail.People.Count));
        foreach (var c in new[] { O("Ann"), Gm("Ann").Data })
            Assert.Equal(("Acme", "555 010 1111"), (c.Company, c.Phones.Single().Number));
        Assert.Equal(Gm("Ann").ResourceName, O("Ann").LinkedId);
        Assert.Empty(_state.GetMatchDecisions());
        await AssertSettled();
    }

    [Fact]
    public async Task Switching_from_outlook_to_gmail_keeps_phone_edits_instead_of_overwriting_them()
    {
        _settings.Sync.Direction = SyncDirection.OutlookToGmail;
        _outlook.Contacts.Add(Person("o1", "Ann", "Lee", email: "ann@x.com"));
        await Run();

        _settings.Sync.Direction = SyncDirection.TwoWay;
        EditGmail("Ann", c => c with { Phones = [new("555 010 9999", PhoneKind.Mobile)] });
        Assert.Equal(SyncOutcome.NeedsFirstSyncApproval, (await Run(approve: false)).Outcome);
        var r = await Run();
        Assert.Empty(r.Plan.Creates);
        Assert.Empty(r.Plan.Outlook.Creates);
        Assert.Equal("555 010 9999", O("Ann").Phones.Single().Number);
        Assert.Single(_gmail.People);
        await AssertSettled();
    }

    [Fact]
    public async Task Labels_and_categories_sync_but_not_contactsyncs_own_or_folder_labels()
    {
        _outlook.Contacts.Add(Person("o1", "Ann", "Lee", folder: "Family") with { Categories = ["VIP"] });
        await Run();
        EditGmail("Ann", c => c with { Categories = [.. c.Categories, "Golf", GmailLabels.Managed, "Family", "starred"] });
        await Run();
        Assert.Equal(["Golf", "VIP"], O("Ann").Categories.Order());

        EditOutlook("Ann", c => c with { Categories = ["Golf"] });
        await Run();
        Assert.DoesNotContain("VIP", Gm("Ann").Data.Categories);
        Assert.Contains("Golf", Gm("Ann").Data.Categories);
    }

    [Fact]
    public async Task Leaving_both_scopes_unlinks_without_deleting()
    {
        _settings.Sync.OutlookScope = new OutlookScope { Mode = ScopeMode.Filtered, Categories = ["Sync"] };
        _settings.Sync.GmailScope = new GmailScope { Mode = ScopeMode.Filtered, Label = "Sync" };
        _outlook.Contacts.Add(Person("o1", "Ann", "Lee") with { Categories = ["Sync"] });
        _outlook.Contacts.Add(Person("o2", "Out", "OfScope"));
        _gmail.People.Add(Labelled("people/1", "Bob", "Hall", "Sync"));
        _gmail.People.Add(Labelled("people/2", "Also", "Out"));
        await Run();
        Assert.Equal(3, _outlook.Contacts.Count);
        Assert.Equal(3, _gmail.People.Count);

        EditOutlook("Ann", c => c with { Categories = [] });
        EditGmail("Ann", c => c with { Categories = [] });
        var r = await Run();
        Assert.Single(r.Plan.Outlook.Unlinks);
        Assert.Single(r.Plan.GmailUnlinks);
        Assert.Equal((3, 3), (_outlook.Contacts.Count, _gmail.People.Count));
        await AssertSettled();
    }

    private static TargetContact Labelled(string rn, string given, string surname, params string[] labels) =>
        GmailOnly(rn, given, surname) with { Data = Person(rn, given, surname) with { Categories = labels } };
}
