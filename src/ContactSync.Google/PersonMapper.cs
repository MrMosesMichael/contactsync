using ContactSync.Core.Model;
using Google.Apis.PeopleService.v1.Data;
using Contact = ContactSync.Core.Model.Contact;
using EmailAddress = ContactSync.Core.Model.EmailAddress;
using PhoneNumber = ContactSync.Core.Model.PhoneNumber;
using GEmail = Google.Apis.PeopleService.v1.Data.EmailAddress;
using GPhone = Google.Apis.PeopleService.v1.Data.PhoneNumber;
using GAddress = Google.Apis.PeopleService.v1.Data.Address;

namespace ContactSync.Google;

/// <summary>Canonical contact ↔ Google People API Person.</summary>
internal static class PersonMapper
{
    public const string SourceIdKey = "outlookSyncId";
    public const string HashKey = "outlookSyncHash";
    public const string MyContactsGroup = "contactGroups/myContacts";

    /// <summary>Fields the sync owns on managed contacts. Anything else on the Gmail contact (photo, relations, events, custom fields) is left alone.</summary>
    public const string OwnedFields = "names,nicknames,organizations,emailAddresses,phoneNumbers,addresses,birthdays,urls,biographies,clientData,memberships";
    public const string ReadMask = OwnedFields + ",metadata";
    /// <summary>A contact's details, without ContactSync's marker or its labels.</summary>
    public const string DetailFields = "names,nicknames,organizations,emailAddresses,phoneNumbers,addresses,birthdays,urls,biographies";
    public const string BackupMask =
        "addresses,biographies,birthdays,calendarUrls,clientData,emailAddresses,events,externalIds,imClients,interests," +
        "locales,locations,memberships,metadata,miscKeywords,names,nicknames,occupations,organizations,phoneNumbers," +
        "photos,relations,sipAddresses,skills,urls,userDefined";

    public static Person ToPerson(Contact c, string hash, IList<Membership> memberships)
    {
        var hasStructuredName = c.GivenName is not null || c.Surname is not null || c.MiddleName is not null;
        var p = new Person
        {
            Names = hasStructuredName
                ? [new Name { GivenName = c.GivenName, MiddleName = c.MiddleName, FamilyName = c.Surname, HonorificPrefix = c.Prefix, HonorificSuffix = c.Suffix }]
                : c.DisplayName is not null
                    ? [new Name { UnstructuredName = c.DisplayName, HonorificPrefix = c.Prefix, HonorificSuffix = c.Suffix }]
                    : [],
            Nicknames = c.Nickname is null ? [] : [new Nickname { Value = c.Nickname }],
            Organizations = c.Company is null && c.JobTitle is null && c.Department is null
                ? []
                : [new Organization { Name = c.Company, Title = c.JobTitle, Department = c.Department }],
            EmailAddresses = c.Emails.Select(e => new GEmail { Value = e.Address }).ToList(),
            PhoneNumbers = c.Phones.Select(ph => new GPhone { Value = ph.Number, Type = PhoneType(ph.Kind) }).ToList(),
            Addresses = c.Addresses.Select(a => new GAddress
            {
                Type = a.Kind switch { AddressKind.Work => "work", AddressKind.Home => "home", _ => "other" },
                StreetAddress = a.Street,
                City = a.City,
                Region = a.Region,
                PostalCode = a.PostalCode,
                Country = a.Country,
            }).ToList(),
            Birthdays = c.Birthday is { } b
                ? [new Birthday { Date = new Date { Year = b.Year, Month = b.Month, Day = b.Day } }]
                : [],
            Urls = c.Websites.Select(w => new Url { Value = w, Type = "work" }).ToList(),
            Biographies = c.Notes is null ? [] : [new Biography { Value = c.Notes, ContentType = "TEXT_PLAIN" }],
            ClientData =
            [
                new ClientData { Key = SourceIdKey, Value = c.SourceId },
                new ClientData { Key = HashKey, Value = hash },
            ],
            Memberships = memberships,
        };
        return p;
    }

    public static TargetContact ToTarget(Person p, IReadOnlyDictionary<string, string> groupNames)
    {
        var sourceId = p.ClientData?.FirstOrDefault(d => d.Key == SourceIdKey)?.Value;
        var hash = p.ClientData?.FirstOrDefault(d => d.Key == HashKey)?.Value;
        return new TargetContact(p.ResourceName, p.ETag, string.IsNullOrEmpty(sourceId) ? null : sourceId, hash, ToContact(p, groupNames));
    }

    public static Contact ToContact(Person p, IReadOnlyDictionary<string, string> groupNames)
    {
        var name = p.Names?.FirstOrDefault(n => n.Metadata?.Primary == true) ?? p.Names?.FirstOrDefault();
        var org = p.Organizations?.FirstOrDefault();
        var bday = p.Birthdays?.FirstOrDefault(b => b.Date is not null)?.Date;
        var labels = (p.Memberships ?? [])
            .Select(m => m.ContactGroupMembership?.ContactGroupResourceName)
            .Where(r => r is not null && groupNames.ContainsKey(r))
            .Select(r => groupNames[r!])
            .ToList();

        return ContactNormalizer.Normalize(new Contact
        {
            SourceId = p.ResourceName,
            Prefix = name?.HonorificPrefix,
            GivenName = name?.GivenName,
            MiddleName = name?.MiddleName,
            Surname = name?.FamilyName,
            Suffix = name?.HonorificSuffix,
            DisplayName = name?.DisplayName ?? name?.UnstructuredName,
            Nickname = p.Nicknames?.FirstOrDefault()?.Value,
            Company = org?.Name,
            JobTitle = org?.Title,
            Department = org?.Department,
            Emails = (p.EmailAddresses ?? []).Where(e => e.Value is not null).Select(e => new EmailAddress(e.Value)).ToList(),
            Phones = (p.PhoneNumbers ?? []).Where(ph => ph.Value is not null).Select(ph => new PhoneNumber(ph.Value, PhoneKindFrom(ph.Type))).ToList(),
            Addresses = (p.Addresses ?? []).Select(a => new PostalAddress(
                a.Type switch { "work" => AddressKind.Work, "home" => AddressKind.Home, _ => AddressKind.Other },
                a.StreetAddress, a.City, a.Region, a.PostalCode, a.Country)).ToList(),
            Websites = (p.Urls ?? []).Where(u => u.Value is not null).Select(u => u.Value).ToList(),
            Birthday = bday is { Month: { } m, Day: { } d } ? new PartialDate(bday.Year is > 0 ? bday.Year : null, m, d) : null,
            Notes = p.Biographies?.FirstOrDefault()?.Value,
            Categories = labels,
            ModifiedUtc = p.Metadata?.Sources?.Where(s => s.Type == "CONTACT").Select(s => s.UpdateTimeDateTimeOffset).FirstOrDefault(t => t is not null),
        });
    }

    internal static string PhoneType(PhoneKind kind) => kind switch
    {
        PhoneKind.Mobile => "mobile",
        PhoneKind.Work => "work",
        PhoneKind.Home => "home",
        PhoneKind.WorkFax => "workFax",
        PhoneKind.HomeFax => "homeFax",
        PhoneKind.Pager => "pager",
        PhoneKind.Main => "main",
        _ => "other",
    };

    internal static PhoneKind PhoneKindFrom(string? type) => type switch
    {
        "mobile" => PhoneKind.Mobile,
        "work" => PhoneKind.Work,
        "home" => PhoneKind.Home,
        "workFax" => PhoneKind.WorkFax,
        "homeFax" => PhoneKind.HomeFax,
        "pager" => PhoneKind.Pager,
        "main" => PhoneKind.Main,
        _ => PhoneKind.Other,
    };

    public static Membership GroupMembership(string groupResourceName) =>
        new() { ContactGroupMembership = new ContactGroupMembership { ContactGroupResourceName = groupResourceName } };
}
