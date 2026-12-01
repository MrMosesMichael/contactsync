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

    /// <summary>Slot usage counted on the raw contact: X.500 addresses we don't sync still take an email slot.</summary>
    public static OutlookSlots SlotsOf(GContact g) => new()
    {
        Emails = g.EmailAddresses?.Count ?? 0,
        HasMobile = !string.IsNullOrWhiteSpace(g.MobilePhone),
        BusinessPhones = (g.BusinessPhones ?? []).Count(p => !string.IsNullOrWhiteSpace(p)),
        HomePhones = (g.HomePhones ?? []).Count(p => !string.IsNullOrWhiteSpace(p)),
        HasBusinessAddress = HasAddress(g.BusinessAddress),
        HasHomeAddress = HasAddress(g.HomeAddress),
        HasOtherAddress = HasAddress(g.OtherAddress),
        HasWebsite = !string.IsNullOrWhiteSpace(g.BusinessHomePage),
        HasBirthday = g.Birthday is not null,
        HasName = !string.IsNullOrWhiteSpace(g.GivenName) || !string.IsNullOrWhiteSpace(g.Surname),
        HasNickname = !string.IsNullOrWhiteSpace(g.NickName),
        HasCompany = !string.IsNullOrWhiteSpace(g.CompanyName),
        HasJobTitle = !string.IsNullOrWhiteSpace(g.JobTitle),
    };

    private static bool HasAddress(GAddress? a) =>
        a is not null && new[] { a.Street, a.City, a.State, a.PostalCode, a.CountryOrRegion }.Any(s => !string.IsNullOrWhiteSpace(s));

    /// <summary>A PATCH body that sets only the slots the placement fills. Collections keep their existing entries first.</summary>
    public static GContact ToPatch(GContact existing, OutlookPlacement p)
    {
        var patch = new GContact();
        var notes = p.NotesToAppend;

        if (p.Emails.Count > 0)
            patch.EmailAddresses = [.. existing.EmailAddresses ?? [], .. p.Emails.Select(e => new global::Microsoft.Graph.Models.EmailAddress { Address = e, Name = e })];
        if (p.MobilePhone is not null) patch.MobilePhone = p.MobilePhone;
        if (p.BusinessPhones.Count > 0) patch.BusinessPhones = [.. (existing.BusinessPhones ?? []).Where(x => !string.IsNullOrWhiteSpace(x)), .. p.BusinessPhones];
        if (p.HomePhones.Count > 0) patch.HomePhones = [.. (existing.HomePhones ?? []).Where(x => !string.IsNullOrWhiteSpace(x)), .. p.HomePhones];
        if (p.BusinessAddress is { } ba) patch.BusinessAddress = ToGraph(ba);
        if (p.HomeAddress is { } ha) patch.HomeAddress = ToGraph(ha);
        if (p.OtherAddress is { } oa) patch.OtherAddress = ToGraph(oa);
        if (p.Website is not null) patch.BusinessHomePage = p.Website;
        if (p.Birthday is { Year: { } year } b)
        {
            // Midnight UTC, as Graph documents; ToPartialDate reads it back as the same day.
            patch.Birthday = new DateTimeOffset(year, b.Month, b.Day, 0, 0, 0, TimeSpan.Zero);
        }
        else if (p.Birthday is { } noYear)
        {
            // Graph has no way to write a birthday without a year; keep it in the notes instead.
            notes = OutlookPlacement.AppendNotes(notes, $"Birthday: {ContactAdditions.Format(noYear)}");
        }
        if (p.GivenName is not null) patch.GivenName = p.GivenName;
        if (p.Surname is not null) patch.Surname = p.Surname;
        if ((p.GivenName ?? p.Surname) is not null && string.IsNullOrWhiteSpace(existing.DisplayName))
            patch.DisplayName = string.Join(' ', new[] { p.GivenName, p.Surname }.Where(s => s is not null));
        if (p.Nickname is not null) patch.NickName = p.Nickname;
        if (p.Company is not null) patch.CompanyName = p.Company;
        if (p.JobTitle is not null) patch.JobTitle = p.JobTitle;
        if (notes is not null) patch.PersonalNotes = OutlookPlacement.AppendNotes(existing.PersonalNotes, notes);
        return patch;
    }

    private static GAddress ToGraph(PostalAddress a) => new()
    {
        Street = a.Street,
        City = a.City,
        State = a.Region,
        PostalCode = a.PostalCode,
        CountryOrRegion = a.Country,
    };

    private static void AddAddress(List<PostalAddress> list, GAddress? a, AddressKind kind)
    {
        if (a is null) return;
        list.Add(new PostalAddress(kind, a.Street, a.City, a.State, a.PostalCode, a.CountryOrRegion));
    }
}
