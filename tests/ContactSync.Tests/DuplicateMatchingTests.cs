using ContactSync.Core.Matching;
using ContactSync.Core.Model;
using ContactSync.Core.Planning;
using ContactSync.Hosting;
using static ContactSync.Tests.TestData;

namespace ContactSync.Tests;

public class DuplicateMatchingTests
{
    private static TargetContact Gmail(string rn, Contact data) => new(rn, "g", null, null, data with { SourceId = rn });

    [Theory]
    [InlineData("Dr. Robert O'Brien Jr.", "robert obrien")]
    [InlineData("  José   Núñez ", "jose nunez")]
    [InlineData("Mr.", "mr")]
    public void Cleans_names(string input, string expected) => Assert.Equal(expected, NameMatching.Clean(input));

    [Theory]
    [InlineData("Robert", "Smith", "Bob", "Smith", NameRelation.Similar)]
    [InlineData("Bob", "Smith", "Rob", "Smith", NameRelation.Similar)]
    [InlineData("J", "Smith", "John", "Smith", NameRelation.Similar)]
    [InlineData("Jon", "Smith", "John", "Smith", NameRelation.Similar)]
    [InlineData("Katherine", "Jones", "Kate", "Jones", NameRelation.Similar)]
    [InlineData("John", "Smith", "john", "SMITH", NameRelation.Same)]
    [InlineData("John", "Smith", "Mary", "Smith", NameRelation.Different)]
    [InlineData("John", "Smith", "John", "Baker", NameRelation.Different)]
    public void Compares_names(string g1, string s1, string g2, string s2, NameRelation expected) =>
        Assert.Equal(expected, NameMatching.Compare(NameMatching.KeyOf(Person("a", g1, s1)), NameMatching.KeyOf(Person("b", g2, s2))));

    [Fact]
    public void Display_name_only_contacts_compare_by_first_and_last_word()
    {
        var a = new Contact { SourceId = "a", DisplayName = "Bob Q. Smith" };
        var b = Person("b", "Robert", "Smith");
        Assert.Equal(NameRelation.Similar, NameMatching.Compare(NameMatching.KeyOf(a), NameMatching.KeyOf(b)));
    }

    [Theory]
    [InlineData("+1 (555) 010-1234", "5550101234")]
    [InlineData("1-555-010-1234 ext. 22", "5550101234")]
    [InlineData("555.010.1234x9", "5550101234")]
    [InlineData("010-1234", null)]
    public void Phone_keys(string number, string? key) => Assert.Equal(key, PhoneMatching.Key(number));

    [Fact]
    public void Shared_email_with_compatible_name_is_likely()
    {
        var o = Person("o1", "Robert", "Lee", email: "Rob@Example.com");
        var g = Gmail("people/1", Person("x", "Bob", "Lee", email: "rob@example.com"));
        var d = Assert.Single(DuplicateMatcher.Find([o], [g], []));
        Assert.Equal(MatchStrength.Likely, d.Strength);
        Assert.Contains(d.Reasons, r => r.StartsWith("Same email"));
    }

    [Fact]
    public void Shared_phone_with_different_names_is_only_possible()
    {
        // e.g. an office main line saved under two people
        var o = Person("o1", "Ann", "Lee", phone: "555 010 1234");
        var g = Gmail("people/1", Person("x", "Tom", "Baker", phone: "(555) 010-1234"));
        var d = Assert.Single(DuplicateMatcher.Find([o], [g], []));
        Assert.Equal(MatchStrength.Possible, d.Strength);
        Assert.Contains(d.Reasons, r => r.StartsWith("Different names"));
    }

    [Fact]
    public void Same_name_alone_is_likely_unless_their_details_conflict()
    {
        var o = Person("o1", "Ann", "Lee", email: "ann@work.com");
        Assert.Equal(MatchStrength.Likely, Assert.Single(DuplicateMatcher.Find([o], [Gmail("people/1", Person("x", "Ann", "Lee", phone: "555 010 1234"))], [])).Strength);
        Assert.Equal(MatchStrength.Possible, Assert.Single(DuplicateMatcher.Find([o], [Gmail("people/1", Person("x", "Ann", "Lee", email: "ann@home.com"))], [])).Strength);
    }

    [Fact]
    public void Unrelated_contacts_and_managed_copies_are_not_candidates()
    {
        var o = Person("o1", "Ann", "Lee", email: "ann@example.com");
        var managed = Managed(o, "people/m1");
        var stranger = Gmail("people/2", Person("x", "Mary", "Lee"));
        var dups = DuplicateMatcher.Find([o], [managed, stranger], []);
        Assert.Empty(dups);
    }

    [Fact]
    public void Picks_the_best_outlook_match_and_respects_decisions()
    {
        var office = Person("o1", "Ann", "Lee", phone: "555 010 1234");
        var tom = Person("o2", "Tom", "Baker", phone: "555 010 1234", email: "tom@example.com");
        var g = Gmail("people/1", Person("x", "Tom", "Baker", phone: "555-010-1234"));

        var d = Assert.Single(DuplicateMatcher.Find([office, tom], [g], []));
        Assert.Equal("o2", d.Outlook.SourceId);

        var notTom = new MatchDecision("people/1", "o2", MatchDecisionKind.NotDuplicate, DateTimeOffset.UtcNow);
        var next = Assert.Single(DuplicateMatcher.Find([office, tom], [g], [notTom]));
        Assert.Equal("o1", next.Outlook.SourceId);
    }

    [Fact]
    public void Additions_include_only_what_outlook_lacks()
    {
        var o = Person("o1", "Ann", "Lee", email: "ann@example.com", phone: "555 010 1234") with { Notes = "Met at conference. Likes golf." };
        var g = new Contact
        {
            SourceId = "g",
            GivenName = "Annie",
            Surname = "Lee",
            Emails = [new("ANN@example.com"), new("ann@home.net")],
            Phones = [new("+1 555-010-1234", PhoneKind.Mobile), new("555 777 8888", PhoneKind.Home)],
            Birthday = new PartialDate(null, 5, 10),
            Company = "Acme",
            Notes = "likes golf",
        };
        var add = ContactAdditions.Compute(o, g);
        Assert.Equal("ann@home.net", Assert.Single(add.Emails).Address);
        Assert.Equal("555 777 8888", Assert.Single(add.Phones).Number);
        Assert.Equal(new PartialDate(null, 5, 10), add.Birthday);
        Assert.Equal("Acme", add.Company);
        Assert.Null(add.GivenName);  // Outlook's name wins
        Assert.Null(add.Notes);      // already contained
        Assert.True(add.Except(o with { Emails = [new("ann@home.net")], Phones = [new("5557778888", PhoneKind.Work)], Birthday = new PartialDate(1980, 5, 10), Company = "X" }).IsEmpty);
    }

    [Fact]
    public void Placement_fills_outlook_slots_and_puts_the_rest_in_notes()
    {
        var slots = new OutlookSlots { Emails = 2, HasMobile = true, BusinessPhones = 2, HomePhones = 1, HasHomeAddress = true };
        var add = new ContactAdditions
        {
            Emails = [new("a@x.com"), new("b@x.com")],
            Phones = [new("111 111 1111", PhoneKind.Mobile), new("222 222 2222", PhoneKind.Work), new("333 333 3333", PhoneKind.WorkFax)],
            Addresses = [new PostalAddress(AddressKind.Home, "1 Main St", "Town", null, null, null)],
            Notes = "Gmail note",
        };
        var p = OutlookPlacement.Plan(slots, add, DateTimeOffset.Now);
        Assert.Equal(["a@x.com"], p.Emails);
        Assert.Null(p.MobilePhone);
        Assert.Equal(["111 111 1111"], p.HomePhones);   // mobile taken → home
        Assert.Empty(p.BusinessPhones);                 // business full
        Assert.Equal("1 Main St", p.OtherAddress?.Street);
        Assert.NotNull(p.NotesToAppend);
        Assert.Contains("Email: b@x.com", p.NotesToAppend);
        Assert.Contains("Phone (work): 222 222 2222", p.NotesToAppend);
        Assert.Contains("Phone (work fax): 333 333 3333", p.NotesToAppend);
        Assert.Contains("Gmail note", p.NotesToAppend);
        Assert.Equal("old\n\nnew", OutlookPlacement.AppendNotes("old\n", "new"));
    }

    [Fact]
    public void Planner_adopts_or_removes_merged_gmail_contacts()
    {
        var a = Person("o1", "Ann", "Lee");
        var b = Person("o2", "Ben", "Hall");
        var gA = Gmail("people/a", Person("x", "Ann", "Lee"));
        var gA2 = Gmail("people/a2", Person("x", "Annie", "Lee"));
        var gB = Gmail("people/b", Person("x", "Ben", "Hall"));
        var now = DateTimeOffset.UtcNow;
        MatchDecision[] decisions =
        [
            new("people/a", "o1", MatchDecisionKind.Merge, now),
            new("people/a2", "o1", MatchDecisionKind.Merge, now.AddSeconds(1)),
            new("people/b", "o2", MatchDecisionKind.Merge, now),
        ];

        // o2 is already synced, o1 isn't.
        var plan = SyncPlanner.Plan([a, b], [gA, gA2, gB, Managed(b, "people/m2")], NoLinks(), Safety, decisions: decisions);

        Assert.Empty(plan.Creates);
        var adopt = Assert.Single(plan.Updates);
        Assert.Equal((UpdateReason.Adopted, "people/a"), (adopt.Reason, adopt.Existing.ResourceName));
        Assert.Equal(["people/a2", "people/b"], plan.Deletes.Select(d => d.Existing.ResourceName).Order());
        Assert.All(plan.Deletes, d => Assert.Equal(DeleteReason.MergedIntoOutlook, d.Reason));
        Assert.Equal(3, plan.Merges.Count);
        Assert.Equal(0, plan.GmailOnlyCount);
        Assert.False(plan.IsHeld);
    }

    [Fact]
    public async Task Test_mode_file_source_applies_merges()
    {
        var file = Path.Combine(Path.GetTempPath(), $"contactsync-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(file, """[{ "sourceId": "T1", "givenName": "Ann", "surname": "Lee", "phones": [{ "number": "555 010 1234", "kind": "Mobile" }] }]""");
        try
        {
            var source = new JsonFileContactSource(file);
            var add = new ContactAdditions { Phones = [new("555 777 8888", PhoneKind.Mobile), new("555-010-1234", PhoneKind.Work)] };
            await source.AddDetailsAsync("T1", add, default);
            await source.AddDetailsAsync("T1", add, default); // repeat adds nothing

            var c = Assert.Single(await source.ReadAllAsync(default));
            Assert.Equal(["555 010 1234", "555 777 8888"], c.Phones.Select(p => p.Number));
            Assert.Equal(PhoneKind.Home, c.Phones[1].Kind);
            Assert.DoesNotContain("bestName", await File.ReadAllTextAsync(file));
        }
        finally { File.Delete(file); }
    }
}
