using ContactSync.Core.Model;

namespace ContactSync.Tests;

public class ContentHasherTests
{
    [Fact]
    public void Same_content_same_hash_regardless_of_source_id()
    {
        var a = TestData.Person("A", "Bob", "Smith", "bob@x.com");
        var b = a with { SourceId = "B" };
        Assert.Equal(ContentHasher.Compute(a), ContentHasher.Compute(b));
    }

    [Fact]
    public void Insignificant_whitespace_and_empty_entries_do_not_change_hash()
    {
        var a = TestData.Person("A", "Bob", "Smith", "bob@x.com");
        var b = a with
        {
            GivenName = "  Bob ",
            Surname = "Smith\t",
            Emails = [new EmailAddress(" bob@x.com "), new EmailAddress("   "), new EmailAddress("BOB@x.com")],
            Notes = "   ",
        };
        Assert.Equal(ContentHasher.Compute(a), ContentHasher.Compute(b));
    }

    [Fact]
    public void Real_changes_change_hash()
    {
        var a = TestData.Person("A", "Bob", "Smith", "bob@x.com");
        Assert.NotEqual(ContentHasher.Compute(a), ContentHasher.Compute(a with { JobTitle = "CEO" }));
        Assert.NotEqual(ContentHasher.Compute(a), ContentHasher.Compute(a with { FolderPath = "Family" }));
        Assert.NotEqual(ContentHasher.Compute(a), ContentHasher.Compute(a with { Birthday = new PartialDate(null, 5, 10) }));
        Assert.NotEqual(
            ContentHasher.Compute(a with { Phones = [new PhoneNumber("555", PhoneKind.Mobile)] }),
            ContentHasher.Compute(a with { Phones = [new PhoneNumber("555", PhoneKind.Work)] }));
    }
}
