using System.Globalization;
using System.Text.Json.Nodes;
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

    /// <summary>ContactSync's marker on an Outlook contact: the Gmail contact it's linked to. A named MAPI property in
    /// ContactSync's own property set, so it never clashes with anything else and survives moves between folders.</summary>
    public const string LinkPropertyId = "String {8e3c2f6a-4b1d-4c7e-9a52-3f0d6b7e1c94} Name ContactSyncLink";

    /// <summary>Extra fields read when Outlook writes are enabled.</summary>
    public static readonly string[] WriteModeFields = ["lastModifiedDateTime"];

    public static readonly string[] LinkExpand = [$"singleValueExtendedProperties($filter=id eq '{LinkPropertyId}')"];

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
            FolderId = g.ParentFolderId,
            LinkedId = g.SingleValueExtendedProperties?
                .FirstOrDefault(p => string.Equals(p.Id, LinkPropertyId, StringComparison.OrdinalIgnoreCase))?.Value is { Length: > 0 } link ? link : null,
            ModifiedUtc = g.LastModifiedDateTime,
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

    /// <summary>
    /// The JSON body for creating or replacing an Outlook contact: <paramref name="contact"/> fitted to Outlook's slots,
    /// with every synced field present (null or [] clears it), plus the link marker. Graph ignores fields a body
    /// leaves out, so sending them all makes the stored contact exactly the projected one.
    /// </summary>
    public static JsonObject ToGraphBody(Contact contact, string? linkedId)
    {
        var c = OutlookShape.Project(contact);
        var phones = c.Phones;
        var body = new JsonObject
        {
            ["title"] = c.Prefix,
            ["givenName"] = c.GivenName,
            ["middleName"] = c.MiddleName,
            ["surname"] = c.Surname,
            ["generation"] = c.Suffix,
            ["displayName"] = c.DisplayName,
            ["nickName"] = c.Nickname,
            ["companyName"] = c.Company,
            ["jobTitle"] = c.JobTitle,
            ["department"] = c.Department,
            ["emailAddresses"] = new JsonArray(c.Emails.Select(e => (JsonNode)new JsonObject { ["address"] = e.Address, ["name"] = e.Address }).ToArray()),
            ["mobilePhone"] = phones.FirstOrDefault(p => p.Kind == PhoneKind.Mobile)?.Number,
            ["businessPhones"] = new JsonArray(phones.Where(p => p.Kind == PhoneKind.Work).Select(p => (JsonNode?)p.Number).ToArray()),
            ["homePhones"] = new JsonArray(phones.Where(p => p.Kind == PhoneKind.Home).Select(p => (JsonNode?)p.Number).ToArray()),
            ["businessAddress"] = AddressJson(c.Addresses.FirstOrDefault(a => a.Kind == AddressKind.Work)),
            ["homeAddress"] = AddressJson(c.Addresses.FirstOrDefault(a => a.Kind == AddressKind.Home)),
            ["otherAddress"] = AddressJson(c.Addresses.FirstOrDefault(a => a.Kind == AddressKind.Other)),
            ["businessHomePage"] = c.Websites.FirstOrDefault(),
            // Midnight UTC, as Graph documents; ToPartialDate reads it back as the same day.
            ["birthday"] = c.Birthday is { Year: { } year } b
                ? new DateTimeOffset(year, b.Month, b.Day, 0, 0, 0, TimeSpan.Zero).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture)
                : null,
            ["personalNotes"] = c.Notes,
            ["categories"] = new JsonArray(c.Categories.Select(x => (JsonNode?)x).ToArray()),
            ["singleValueExtendedProperties"] = LinkJson(linkedId),
        };
        return body;
    }

    /// <summary>The marker as Graph expects it. Graph can't remove an extended property, so "no link" is an empty value.</summary>
    public static JsonArray LinkJson(string? linkedId) =>
        new(new JsonObject { ["id"] = LinkPropertyId, ["value"] = linkedId ?? "" });

    private static JsonObject AddressJson(PostalAddress? a) => new()
    {
        ["street"] = a?.Street,
        ["city"] = a?.City,
        ["state"] = a?.Region,
        ["postalCode"] = a?.PostalCode,
        ["countryOrRegion"] = a?.Country,
    };

    private static void AddAddress(List<PostalAddress> list, GAddress? a, AddressKind kind)
    {
        if (a is null) return;
        list.Add(new PostalAddress(kind, a.Street, a.City, a.State, a.PostalCode, a.CountryOrRegion));
    }
}
