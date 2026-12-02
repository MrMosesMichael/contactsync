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
        // The only other link is the office number both Outlook contacts list, and the names differ: no suggestion.
        Assert.Empty(DuplicateMatcher.Find([office, tom], [g], [notTom]));
    }

    [Fact]
    public void Shared_office_line_with_different_names_is_not_a_duplicate()
    {
        static Contact With(Contact c, PhoneKind kind) => c with { Phones = [new(c.Phones[0].Number, kind)] };
        var ann = With(Person("o1", "Ann", "Lee", phone: "555 010 1234"), PhoneKind.Work);
        var bob = Gmail("people/1", Person("x", "Bob", "Hall", phone: "(555) 010-1234"));

        // Work number on the Outlook side, different names: colleagues, not a duplicate.
        Assert.Empty(DuplicateMatcher.Find([ann], [bob], []));
        // Work number on the Gmail side only.
        var annMobile = Person("o1", "Ann", "Lee", phone: "555 010 1234");
        Assert.Empty(DuplicateMatcher.Find([annMobile], [Gmail("people/1", With(bob.Data, PhoneKind.Work))], []));
        // A number two Outlook contacts share is a switchboard, whatever it's marked.
        var cat = Person("o2", "Cat", "Moss", phone: "555-010-1234");
        Assert.Empty(DuplicateMatcher.Find([annMobile, cat], [bob], []));
        // A shared mobile with different names is still worth a look.
        Assert.Equal(MatchStrength.Possible, Assert.Single(DuplicateMatcher.Find([annMobile], [bob], [])).Strength);
        // Same name plus a shared office line is still a likely duplicate.
        var ann2 = Gmail("people/2", Person("x", "Ann", "Lee", phone: "555.010.1234"));
        Assert.Equal(MatchStrength.Likely, Assert.Single(DuplicateMatcher.Find([ann], [ann2], [])).Strength);
    }

    [Fact]
    public void Additions_list_only_what_outlook_lacks()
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
}
