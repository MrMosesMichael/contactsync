using System.Globalization;
using ContactSync.Core.Matching;
using ContactSync.Core.Model;
using GContact = Microsoft.Graph.Models.Contact;
using GAddress = Microsoft.Graph.Models.PhysicalAddress;

namespace ContactSync.Microsoft;

/// <summary>
/// Microsoft Graph contact → canonical contact.
/// Known Graph v1.0 gaps (Phase 2, via extended properties): fax numbers, pager, anniversary, typed email labels.
/// </summary>
internal static class GraphContactMapper
{
    public static readonly string[] SelectFields =
    [
        "id", "parentFolderId", "displayName", "givenName", "middleName", "surname", "title", "generation", "nickName",
        "companyName", "jobTitle", "department", "emailAddresses", "businessPhones", "homePhones", "mobilePhone",
        "businessAddress", "homeAddress", "otherAddress", "birthday", "personalNotes", "categories", "businessHomePage",
    ];

    public static Contact ToContact(GContact g, string? folderPath)
    {
        var phones = new List<PhoneNumber>();
        if (!string.IsNullOrWhiteSpace(g.MobilePhone)) phones.Add(new PhoneNumber(g.MobilePhone, PhoneKind.Mobile));
        phones.AddRange((g.BusinessPhones ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => new PhoneNumber(p!, PhoneKind.Work)));
        phones.AddRange((g.HomePhones ?? []).Where(p => !string.IsNullOrWhiteSpace(p)).Select(p => new PhoneNumber(p!, PhoneKind.Home)));

        var addresses = new List<PostalAddress>();
        AddAddress(addresses, g.BusinessAddress, AddressKind.Work);
        AddAddress(addresses, g.HomeAddress, AddressKind.Home);
        AddAddress(addresses, g.OtherAddress, AddressKind.Other);

        var contact = new Contact
        {
            SourceId = g.Id ?? throw new InvalidOperationException("Graph returned a contact without an id."),
            FolderPath = folderPath,
            Prefix = g.Title,
            GivenName = g.GivenName,
            MiddleName = g.MiddleName,
            Surname = g.Surname,
            Suffix = g.Generation,
            DisplayName = g.DisplayName,
            Nickname = g.NickName,
            Company = g.CompanyName,
            JobTitle = g.JobTitle,
            Department = g.Department,
            Emails = (g.EmailAddresses ?? [])
                .Select(e => e.Address)
                .Where(IsSmtpAddress)
                .Select(a => new EmailAddress(a!))
                .ToList(),
            Phones = phones,
            Addresses = addresses,
            Websites = string.IsNullOrWhiteSpace(g.BusinessHomePage) ? [] : [g.BusinessHomePage],
            Birthday = ToPartialDate(g.Birthday),
            Notes = g.PersonalNotes,
            Categories = (g.Categories ?? []).Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c!).ToList(),
        };
        return ContactNormalizer.Normalize(contact);
    }

    /// <summary>
    /// Exchange contacts for people inside the organization can carry X.500 addresses
    /// ("/o=ExchangeLabs/ou=...") instead of SMTP addresses. Those are useless on a phone.
    /// </summary>
    internal static bool IsSmtpAddress(string? address) =>
        !string.IsNullOrWhiteSpace(address) && !address.TrimStart().StartsWith('/') && address.Contains('@');

    /// <summary>
    /// Outlook stores birthdays as a local midnight converted to UTC, so 10 May can come back as
    /// 2020-05-09T23:00Z or 2020-05-10T11:00Z depending on time zones. Shifting by 12 hours before
    /// taking the date lands on the intended day for any offset between -12 and +12.
    /// Year 1604 is Outlook's "no year" marker.
    /// </summary>
    internal static PartialDate? ToPartialDate(DateTimeOffset? value)
    {
        if (value is null) return null;
        var d = value.Value.UtcDateTime.AddHours(12).Date;
        return new PartialDate(d.Year <= 1604 ? null : d.Year, d.Month, d.Day);
    }

    private static void AddAddress(List<PostalAddress> list, GAddress? a, AddressKind kind)
    {
        if (a is null) return;
        list.Add(new PostalAddress(kind, a.Street, a.City, a.State, a.PostalCode, a.CountryOrRegion));
    }
}
