using ContactSync.Core.Engine;
using ContactSync.Core.Infrastructure;
using ContactSync.Core.Matching;
using ContactSync.Core.Model;
using ContactSync.Core.Planning;
using ContactSync.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using static ContactSync.Tests.TestData;

namespace ContactSync.Tests;

/// <summary>Gmail → Outlook, scopes, and approval when sync settings change.</summary>
public sealed class SyncModesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "contactsync-tests", Guid.NewGuid().ToString("N"));
    private readonly AppPaths _paths;
    private readonly SqliteStateStore _state;
    private readonly FakeSource _outlook = new();
    private readonly FakeTarget _gmail = new();
    private readonly AppSettings _settings = new();

    public SyncModesTests()
    {
        _paths = new AppPaths(_root).EnsureCreated();
        _state = new SqliteStateStore(_paths.StateDb);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    private SyncEngine Engine() => new(_outlook, _gmail, _state, _settings, _paths, NullLogger<SyncEngine>.Instance);
    private Task<SyncResult> Run(SyncMode mode = SyncMode.Apply, bool approve = false, bool allowDeletes = false) =>
        Engine().RunAsync(new SyncRequest(mode, AllowLargeDeletes: allowDeletes, ApproveFirstSync: approve), default);

    private static TargetContact Labelled(string rn, string given, string surname, params string[] labels) =>
        GmailOnly(rn, given, surname) with { Data = Person(rn, given, surname) with { Categories = labels } };

    private void GmailToOutlook(string? label = null)
    {
        _settings.Sync.Direction = SyncDirection.GmailToOutlook;
        if (label is not null) _settings.Sync.GmailScope = new GmailScope { Mode = ScopeMode.Filtered, Label = label };
    }

    [Fact]
    public async Task Gmail_to_outlook_previews_then_mirrors_and_leaves_outlook_only_contacts_alone()
    {
        GmailToOutlook();
        _gmail.People.Add(Labelled("people/1", "Ann", "Lee", "Friends", GmailLabels.Managed, "starred"));
        _outlook.Contacts.Add(Person("o-own", "Work", "Only"));

        var preview = await Run(SyncMode.DryRun);
        Assert.Equal(SyncOutcome.DryRun, preview.Outcome);
        Assert.Single(preview.Plan.Outlook.Creates);
        Assert.Equal(1, preview.Plan.OutlookOnlyCount);
        Assert.Equal(SyncOutcome.NeedsFirstSyncApproval, (await Run()).Outcome);
        Assert.Equal(0, _outlook.Writes);

        var r = await Run(approve: true);
        Assert.Equal(SyncOutcome.Applied, r.Outcome);
        var copy = Assert.Single(_outlook.Contacts, c => c.LinkedId == "people/1");
        Assert.Equal("Ann", copy.GivenName);
        Assert.Equal(["Friends"], copy.Categories); // ContactSync's own and built-in labels aren't copied
        Assert.Contains(_outlook.Contacts, c => c.SourceId == "o-own");
        Assert.Equal(0, _gmail.Writes); // Gmail is the master: never written
        Assert.Contains(Directory.GetDirectories(_paths.BackupsDir), d => d.EndsWith("-outlook", StringComparison.Ordinal));

        var writes = _outlook.Writes;
        Assert.Equal(SyncOutcome.NoChanges, (await Run()).Outcome);
        Assert.Equal(writes, _outlook.Writes); // no echo writes
    }

    [Fact]
    public async Task Gmail_to_outlook_propagates_gmail_edits_and_puts_back_outlook_edits()
    {
        GmailToOutlook();
        _gmail.People.Add(GmailOnly("people/1", "Ann", "Lee", phone: "555 010 1234"));
        await Run(approve: true);

        // Edited in Gmail → Outlook follows.
        _gmail.People[0] = _gmail.People[0] with { Data = _gmail.People[0].Data with { Company = "Acme" } };
        var r1 = await Run();
        Assert.Equal(UpdateReason.ContentChanged, Assert.Single(r1.Plan.Outlook.Updates).Reason);
        Assert.Equal("Acme", _outlook.Contacts.Single().Company);

        // Edited in Outlook → Gmail's version is put back.
        _outlook.Contacts[0] = _outlook.Contacts[0] with { Company = "Changed in Outlook" };
        var r2 = await Run();
        Assert.Equal(UpdateReason.EditedInOutlook, Assert.Single(r2.Plan.Outlook.Updates).Reason);
        Assert.Equal("Acme", _outlook.Contacts.Single().Company);
        Assert.Equal(SyncOutcome.NoChanges, (await Run()).Outcome);
    }

    [Fact]
    public async Task Details_outlook_cannot_hold_never_cause_repeat_updates()
    {
        GmailToOutlook();
        _gmail.People.Add(GmailOnly("people/1", "Ann", "Lee") with
        {
            Data = Person("people/1", "Ann", "Lee") with
            {
                Emails = [new("a@x.com"), new("b@x.com"), new("c@x.com"), new("d@x.com")],
                Phones = [new("111", PhoneKind.Mobile), new("222", PhoneKind.Mobile), new("333", PhoneKind.Mobile), new("444", PhoneKind.Mobile), new("555", PhoneKind.Mobile), new("666", PhoneKind.Mobile)],
                Birthday = new PartialDate(null, 5, 10),
            },
        });
        await Run(approve: true);
        Assert.Equal(3, _outlook.Contacts.Single().Emails.Count);
        var writes = _outlook.Writes;
        Assert.Equal(SyncOutcome.NoChanges, (await Run()).Outcome);
        Assert.Equal(writes, _outlook.Writes);
    }

    [Fact]
    public async Task Gmail_deletions_propagate_and_large_ones_are_held()
    {
        GmailToOutlook();
        for (var i = 0; i < 30; i++) _gmail.People.Add(GmailOnly($"people/{i}", $"P{i}", "Lee"));
        await Run(approve: true);
        Assert.Equal(30, _outlook.Contacts.Count);

        _gmail.People.RemoveAt(0);
        var r = await Run();
        Assert.Equal(DeleteReason.RemovedFromGmail, Assert.Single(r.Plan.Outlook.Deletes).Reason);
        Assert.Equal(29, _outlook.Contacts.Count);

        _gmail.People.RemoveRange(0, 15);
        var held = await Run();
        Assert.Equal(SyncOutcome.Held, held.Outcome);
        Assert.Equal(29, _outlook.Contacts.Count);
        Assert.Equal(SyncOutcome.Applied, (await Run(allowDeletes: true)).Outcome);
        Assert.Equal(14, _outlook.Contacts.Count);
    }

    [Fact]
    public async Task Label_scope_syncs_only_labelled_contacts_and_removing_the_label_unlinks()
    {
        GmailToOutlook(label: "Sync to Outlook");
        _gmail.People.Add(Labelled("people/1", "Ann", "Lee", "Sync to Outlook", "Friends"));
        _gmail.People.Add(Labelled("people/2", "Bob", "Hall", "Friends"));
        await Run(approve: true);

        var copy = Assert.Single(_outlook.Contacts);
        Assert.Equal("people/1", copy.LinkedId);
        Assert.Equal(["Friends"], copy.Categories); // the scope label itself isn't copied

        _gmail.People[0] = Labelled("people/1", "Ann", "Lee", "Friends");
        var r = await Run();
        Assert.Single(r.Plan.Outlook.Unlinks);
        Assert.Empty(r.Plan.Outlook.Deletes);
        var kept = Assert.Single(_outlook.Contacts);
        Assert.Null(kept.LinkedId); // still in Outlook, no longer synced
        Assert.Equal(SyncOutcome.NoChanges, (await Run()).Outcome);
    }

    [Fact]
    public async Task Merging_adopts_the_existing_outlook_contact()
    {
        GmailToOutlook();
        _outlook.Contacts.Add(Person("o1", "Ann", "Lee", email: "ann@example.com"));
        _gmail.People.Add(GmailOnly("people/1", "Ann", "Lee") with { Data = Person("people/1", "Ann", "Lee", email: "ann@example.com", phone: "555 010 1234") });

        var dup = Assert.Single((await Run(SyncMode.DryRun)).Duplicates);
        DuplicateResolver.Apply(_state, [new ReviewChoice(dup, MatchDecisionKind.Merge)], NullLogger.Instance, default);

        var r = await Run(approve: true);
        Assert.Equal(UpdateReason.Adopted, Assert.Single(r.Plan.Outlook.Updates).Reason);
        Assert.Empty(r.Plan.Outlook.Creates);
        var only = Assert.Single(_outlook.Contacts);
        Assert.Equal(("o1", "people/1", "555 010 1234"), (only.SourceId, only.LinkedId, only.Phones.Single().Number));
        Assert.Empty(_state.GetMatchDecisions());
    }

    [Fact]
    public async Task Switching_from_outlook_to_gmail_pairs_existing_copies_and_needs_approval()
    {
        // An install that has been syncing Outlook → Gmail.
        _outlook.Contacts.Add(Person("o1", "Ann", "Lee"));
        await Run(approve: true);
        Assert.Single(_gmail.People);

        GmailToOutlook();
        Assert.Equal(SyncOutcome.NeedsFirstSyncApproval, (await Run()).Outcome);
        var r = await Run(approve: true);
        Assert.Empty(r.Plan.Outlook.Creates); // paired through the Gmail copy's marker, not duplicated
        var only = Assert.Single(_outlook.Contacts);
        Assert.Equal(_gmail.People.Single().ResourceName, only.LinkedId);
        Assert.Equal(SyncOutcome.NoChanges, (await Run()).Outcome);
    }

    [Fact]
    public async Task An_install_approved_before_sync_settings_existed_stays_approved()
    {
        _outlook.Contacts.Add(Person("o1", "Ann", "Lee"));
        _state.SetValue(StateKeys.FirstSyncApproved, "true"); // as on an existing install: no approved signature stored
        Assert.Equal(SyncOutcome.Applied, (await Run()).Outcome);
        Assert.Equal(_settings.Sync.Signature(), _state.GetValue(StateKeys.ApprovedSignature));
    }

    [Fact]
    public async Task Outlook_scope_unlinks_contacts_that_leave_it()
    {
        _settings.Sync.OutlookScope = new OutlookScope { Mode = ScopeMode.Filtered, Folders = ["Family"], Categories = ["VIP"] };
        _outlook.Contacts.Add(Person("o1", "Ann", "Lee", folder: "Family/Kids"));
        _outlook.Contacts.Add(Person("o2", "Bob", "Hall") with { Categories = ["VIP"] });
        _outlook.Contacts.Add(Person("o3", "Cat", "Moss", folder: "Work"));
        await Run(approve: true);
        Assert.Equal(["o1", "o2"], _gmail.People.Select(p => p.ManagedSourceId).Order());

        _outlook.Contacts[1] = _outlook.Contacts[1] with { Categories = [] };
        var r = await Run();
        Assert.Single(r.Plan.GmailUnlinks);
        Assert.Empty(r.Plan.Deletes);
        Assert.Equal(2, _gmail.People.Count);
        Assert.Single(_gmail.People, p => p.IsManaged);
    }

    [Fact]
    public async Task Changing_scope_needs_approval_again()
    {
        _outlook.Contacts.Add(Person("o1", "Ann", "Lee"));
        await Run(approve: true);
        _settings.Sync.OutlookScope = new OutlookScope { Mode = ScopeMode.Filtered, Categories = ["VIP"] };
        Assert.Equal(SyncOutcome.NeedsFirstSyncApproval, (await Run()).Outcome);
    }
}
