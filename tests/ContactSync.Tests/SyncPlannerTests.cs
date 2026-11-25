using ContactSync.Core.Abstractions;
using ContactSync.Core.Model;
using ContactSync.Core.Planning;
using static ContactSync.Tests.TestData;

namespace ContactSync.Tests;

public class SyncPlannerTests
{
    [Fact]
    public void New_outlook_contacts_are_created()
    {
        var plan = SyncPlanner.Plan([Person("o1", "Ann", "Lee")], [], NoLinks(), Safety);
        Assert.Single(plan.Creates);
        Assert.Empty(plan.Updates);
        Assert.Empty(plan.Deletes);
    }

    [Fact]
    public void Unchanged_contacts_produce_no_work()
    {
        var o = Person("o1", "Ann", "Lee");
        var plan = SyncPlanner.Plan([o], [Managed(o, "people/1")], NoLinks(), Safety);
        Assert.False(plan.HasChanges);
        Assert.Equal(1, plan.UnchangedCount);
    }

    [Fact]
    public void Outlook_change_produces_update()
    {
        var before = Person("o1", "Ann", "Lee");
        var after = before with { JobTitle = "CFO" };
        var plan = SyncPlanner.Plan([after], [Managed(before, "people/1")], NoLinks(), Safety);
        var u = Assert.Single(plan.Updates);
        Assert.Equal(UpdateReason.ContentChanged, u.Reason);
        Assert.Equal("people/1", u.Existing.ResourceName);
    }

    [Fact]
    public void Gmail_side_edit_is_detected_by_content_and_overwritten()
    {
        var o = Person("o1", "Ann", "Lee", phone: "555 0100");
        var asWritten = Managed(o, "people/1");
        var links = new Dictionary<string, LinkState>
        {
            ["o1"] = new("o1", "people/1", ContentHasher.Compute(o), ContentHasher.Compute(asWritten.Data), DateTimeOffset.UtcNow),
        };
        var editedOnPhone = asWritten with { Data = asWritten.Data with { Phones = [new PhoneNumber("555 9999", PhoneKind.Mobile)] } };

        var plan = SyncPlanner.Plan([o], [editedOnPhone], links, Safety);
        Assert.Equal(UpdateReason.EditedInGmail, Assert.Single(plan.Updates).Reason);
    }

    [Fact]
    public void Shared_etag_changes_alone_do_not_trigger_updates()
    {
        var o = Person("o1", "Ann", "Lee");
        var asWritten = Managed(o, "people/1", etag: "etag-at-write");
        var links = new Dictionary<string, LinkState>
        {
            ["o1"] = new("o1", "people/1", ContentHasher.Compute(o), ContentHasher.Compute(asWritten.Data), DateTimeOffset.UtcNow),
        };
        var plan = SyncPlanner.Plan([o], [asWritten with { Etag = "etag-bumped-by-another-contact" }], links, Safety);
        Assert.False(plan.HasChanges);
    }

    [Fact]
    public void Gmail_only_contacts_are_never_touched()
    {
        var gmailOnly = Enumerable.Range(0, 50).Select(i => GmailOnly($"people/g{i}", "Pat", $"Person{i}")).ToList();
        var plan = SyncPlanner.Plan([], gmailOnly, NoLinks(), Safety);
        Assert.False(plan.HasChanges);
        Assert.False(plan.IsHeld);
        Assert.Equal(50, plan.GmailOnlyCount);
    }

    [Fact]
    public void Contact_removed_from_outlook_is_deleted_from_gmail()
    {
        var keep = Person("o1", "Ann", "Lee");
        var gone = Person("o2", "Bo", "Ray");
        var plan = SyncPlanner.Plan([keep], [Managed(keep, "people/1"), Managed(gone, "people/2"), GmailOnly("people/g", "X", "Y")], NoLinks(), Safety);
        var d = Assert.Single(plan.Deletes);
        Assert.Equal("people/2", d.Existing.ResourceName);
        Assert.Equal(DeleteReason.RemovedFromOutlook, d.Reason);
        Assert.False(plan.IsHeld);
    }

    [Fact]
    public void Duplicate_managed_copies_are_cleaned_up_keeping_the_linked_one()
    {
        var o = Person("o1", "Ann", "Lee");
        var links = new Dictionary<string, LinkState> { ["o1"] = new("o1", "people/B", "h", null, DateTimeOffset.UtcNow) };
        var plan = SyncPlanner.Plan([o], [Managed(o, "people/A"), Managed(o, "people/B")], links, Safety);
        var d = Assert.Single(plan.Deletes);
        Assert.Equal("people/A", d.Existing.ResourceName);
        Assert.Equal(DeleteReason.DuplicateManagedCopy, d.Reason);
        Assert.Empty(plan.Creates);
    }

    [Fact]
    public void Small_number_of_deletes_is_allowed_even_if_large_percentage()
    {
        var all = Enumerable.Range(0, 20).Select(i => Person($"o{i}", "P", $"{i}")).ToList();
        var target = all.Select((c, i) => Managed(c, $"people/{i}")).ToList();
        var plan = SyncPlanner.Plan(all.Skip(10).ToList(), target, NoLinks(), Safety); // 10 of 20 deleted = 50%, but ≤ 10
        Assert.False(plan.IsHeld);
        Assert.Equal(10, plan.Deletes.Count);
    }

    [Fact]
    public void Mass_deletion_is_held()
    {
        var all = Enumerable.Range(0, 300).Select(i => Person($"o{i}", "P", $"{i}")).ToList();
        var target = all.Select((c, i) => Managed(c, $"people/{i}")).ToList();
        var plan = SyncPlanner.Plan(all.Take(200).ToList(), target, NoLinks(), Safety); // 100 of 300 = 33% > 10%
        Assert.True(plan.IsHeld);
        Assert.Contains("100", plan.HoldReason);
    }

    [Fact]
    public void Empty_outlook_with_existing_synced_contacts_is_held()
    {
        var o = Person("o1", "Ann", "Lee");
        var plan = SyncPlanner.Plan([], [Managed(o, "people/1")], NoLinks(), Safety);
        Assert.True(plan.IsHeld);
    }

    [Fact]
    public void Hold_can_be_overridden()
    {
        var all = Enumerable.Range(0, 300).Select(i => Person($"o{i}", "P", $"{i}")).ToList();
        var target = all.Select((c, i) => Managed(c, $"people/{i}")).ToList();
        var plan = SyncPlanner.Plan([], target, NoLinks(), Safety, allowLargeDeletes: true);
        Assert.False(plan.IsHeld);
        Assert.Equal(300, plan.Deletes.Count);
    }

    [Fact]
    public void Duplicate_source_ids_are_ignored_with_a_warning()
    {
        var o = Person("o1", "Ann", "Lee");
        var plan = SyncPlanner.Plan([o, o], [], NoLinks(), Safety);
        Assert.Single(plan.Creates);
        Assert.Single(plan.Warnings);
    }
}
