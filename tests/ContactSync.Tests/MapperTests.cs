using ContactSync.Core.Engine;
using ContactSync.Core.Infrastructure;
using ContactSync.Core.Model;
using ContactSync.Google;
using ContactSync.Microsoft;
using Google.Apis.PeopleService.v1.Data;
using Contact = ContactSync.Core.Model.Contact;
using EmailAddress = ContactSync.Core.Model.EmailAddress;
using PhoneNumber = ContactSync.Core.Model.PhoneNumber;
using GContact = Microsoft.Graph.Models.Contact;
using GraphEmail = Microsoft.Graph.Models.EmailAddress;
using GraphAddress = Microsoft.Graph.Models.PhysicalAddress;

namespace ContactSync.Tests;

public class GraphContactMapperTests
{
    [Theory]
    [InlineData("2020-05-10T00:00:00Z", 2020, 5, 10)]
    [InlineData("2020-05-10T11:00:00Z", 2020, 5, 10)]
    [InlineData("2020-05-09T23:00:00Z", 2020, 5, 10)] // stored from UTC+1 local midnight
    [InlineData("2020-05-10T05:00:00Z", 2020, 5, 10)] // stored from UTC-5 local midnight
    [InlineData("1604-05-10T00:00:00Z", null, 5, 10)] // Outlook "no year"
    public void Birthday_lands_on_intended_day(string stored, int? year, int month, int day)
    {
        var d = GraphContactMapper.ToPartialDate(DateTimeOffset.Parse(stored));
        Assert.Equal(new PartialDate(year, month, day), d);
    }

    [Fact]
    public void Maps_core_fields_and_drops_x500_addresses()
    {
        var g = new GContact
        {
            Id = "AAMk-immutable",
            GivenName = "Robert",
            Surname = "Smith",
            DisplayName = "Robert Smith",
            CompanyName = "Acme",
            MobilePhone = "+1 555 0100",
            BusinessPhones = ["+1 555 0101", ""],
            HomePhones = ["555 0102"],
            EmailAddresses =
            [
                new GraphEmail { Address = "bob@acme.com" },
                new GraphEmail { Address = "/o=ExchangeLabs/ou=Exchange Administrative Group/cn=Recipients/cn=abc" },
            ],
            HomeAddress = new GraphAddress { Street = "1 Main St", City = "Springfield" },
            BusinessAddress = new GraphAddress(), // empty → dropped
            Categories = ["Clients"],
        };

        var c = GraphContactMapper.ToContact(g, "Work/Vendors");

        Assert.Equal("AAMk-immutable", c.SourceId);
        Assert.Equal(["bob@acme.com"], c.Emails.Select(e => e.Address));
        Assert.Equal([PhoneKind.Mobile, PhoneKind.Work, PhoneKind.Home], c.Phones.Select(p => p.Kind));
        Assert.Equal(AddressKind.Home, Assert.Single(c.Addresses).Kind);
        Assert.Equal(["Work/Vendors", "Clients"], c.Labels);
    }
}

public class PersonMapperTests
{
    [Fact]
    public void Round_trip_preserves_content_hash()
    {
        var original = ContactNormalizer.Normalize(new Contact
        {
            SourceId = "AAMk-1",
            Prefix = "Dr.",
            GivenName = "Ann",
            MiddleName = "Q",
            Surname = "Lee",
            Suffix = "Jr.",
            Nickname = "Annie",
            Company = "Acme",
            JobTitle = "CFO",
            Department = "Finance",
            Emails = [new EmailAddress("ann@acme.com")],
            Phones = [new PhoneNumber("+1 555 0100", PhoneKind.Mobile), new PhoneNumber("555 0101", PhoneKind.Work)],
            Addresses = [new PostalAddress(AddressKind.Work, "1 Main St\nSuite 2", "Springfield", "IL", "62701", "USA")],
            Websites = ["https://acme.com"],
            Birthday = new PartialDate(null, 5, 10),
            Notes = "Met at conference",
        });
        var hash = ContentHasher.Compute(original);

        var person = PersonMapper.ToPerson(original, hash, []);
        person.ResourceName = "people/c1";
        var target = PersonMapper.ToTarget(person, new Dictionary<string, string>());

        Assert.Equal("AAMk-1", target.ManagedSourceId);
        Assert.Equal(hash, target.ManagedHash);
        Assert.Equal(hash, ContentHasher.Compute(target.Data));
    }

    [Fact]
    public void Contact_with_only_display_name_uses_unstructured_name()
    {
        var c = new Contact { SourceId = "x", DisplayName = "Joe's Plumbing" };
        var p = PersonMapper.ToPerson(c, "h", []);
        Assert.Equal("Joe's Plumbing", Assert.Single(p.Names).UnstructuredName);
    }

    [Fact]
    public void Gmail_only_person_has_no_managed_marker()
    {
        var p = new Person { ResourceName = "people/c9", Names = [new Name { GivenName = "Pat" }] };
        var t = PersonMapper.ToTarget(p, new Dictionary<string, string>());
        Assert.False(t.IsManaged);
    }
}

public class ReportTests
{
    [Theory]
    [InlineData("=HYPERLINK(\"x\")", "\"'=HYPERLINK(\"\"x\"\")\"")]
    [InlineData("Smith, John", "\"Smith, John\"")]
    [InlineData("plain", "plain")]
    public void Csv_escapes_and_neutralizes_formulas(string input, string expected) =>
        Assert.Equal(expected, SyncReportWriter.Csv(input));

    [Fact]
    public void VCard_escapes_special_characters()
    {
        var card = VCardWriter.Write([new Contact { SourceId = "x", DisplayName = "A; B, C", Notes = "line1\nline2" }]);
        Assert.Contains("FN:A\\; B\\, C", card);
        Assert.Contains("NOTE:line1\\nline2", card);
    }
}
