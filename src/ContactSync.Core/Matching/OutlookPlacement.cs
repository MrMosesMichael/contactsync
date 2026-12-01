using System.Globalization;
using ContactSync.Core.Model;

namespace ContactSync.Core.Matching;

/// <summary>How full an Outlook contact's fixed slots already are.</summary>
public sealed record OutlookSlots
{
    public const int MaxEmails = 3;
    public const int MaxBusinessPhones = 2;
    public const int MaxHomePhones = 2;

    public int Emails { get; init; }
    public bool HasMobile { get; init; }
    public int BusinessPhones { get; init; }
    public int HomePhones { get; init; }
    public bool HasBusinessAddress { get; init; }
    public bool HasHomeAddress { get; init; }
    public bool HasOtherAddress { get; init; }
    public bool HasWebsite { get; init; }
    public bool HasBirthday { get; init; }
    public bool HasName { get; init; }
    public bool HasNickname { get; init; }
    public bool HasCompany { get; init; }
    public bool HasJobTitle { get; init; }
}

/// <summary>Where each addition goes. Anything without a free slot ends up in <see cref="NotesToAppend"/>.</summary>
public sealed record OutlookPlacement
{
    public IReadOnlyList<string> Emails { get; init; } = [];
    public string? MobilePhone { get; init; }
    public IReadOnlyList<string> BusinessPhones { get; init; } = [];
    public IReadOnlyList<string> HomePhones { get; init; } = [];
    public PostalAddress? BusinessAddress { get; init; }
    public PostalAddress? HomeAddress { get; init; }
    public PostalAddress? OtherAddress { get; init; }
    public string? Website { get; init; }
    public PartialDate? Birthday { get; init; }
    public string? GivenName { get; init; }
    public string? Surname { get; init; }
    public string? Nickname { get; init; }
    public string? Company { get; init; }
    public string? JobTitle { get; init; }
    /// <summary>Text to add to the end of the contact's notes, or null.</summary>
    public string? NotesToAppend { get; init; }

    public static OutlookPlacement Plan(OutlookSlots slots, ContactAdditions add, DateTimeOffset now)
    {
        var overflow = new List<string>();

        var emailRoom = Math.Max(0, OutlookSlots.MaxEmails - slots.Emails);
        var emails = add.Emails.Take(emailRoom).Select(e => e.Address).ToList();
        overflow.AddRange(add.Emails.Skip(emailRoom).Select(e => $"Email: {e.Address}"));

        string? mobile = null;
        var business = new List<string>();
        var home = new List<string>();
        foreach (var p in add.Phones)
        {
            var placed = false;
            foreach (var slot in PreferredSlots(p.Kind))
            {
                switch (slot)
                {
                    case 'm' when !slots.HasMobile && mobile is null:
                        mobile = p.Number; placed = true; break;
                    case 'b' when slots.BusinessPhones + business.Count < OutlookSlots.MaxBusinessPhones:
                        business.Add(p.Number); placed = true; break;
                    case 'h' when slots.HomePhones + home.Count < OutlookSlots.MaxHomePhones:
                        home.Add(p.Number); placed = true; break;
                }
                if (placed) break;
            }
            if (!placed) overflow.Add($"Phone ({ContactAdditions.Describe(p.Kind)}): {p.Number}");
        }

        PostalAddress? businessAddr = null, homeAddr = null, otherAddr = null;
        foreach (var a in add.Addresses)
        {
            var order = a.Kind switch
            {
                AddressKind.Work => "bo",
                AddressKind.Home => "ho",
                _ => "ohb",
            };
            var placed = false;
            foreach (var slot in order)
            {
                if (slot == 'b' && !slots.HasBusinessAddress && businessAddr is null) { businessAddr = a; placed = true; }
                else if (slot == 'h' && !slots.HasHomeAddress && homeAddr is null) { homeAddr = a; placed = true; }
                else if (slot == 'o' && !slots.HasOtherAddress && otherAddr is null) { otherAddr = a; placed = true; }
                if (placed) break;
            }
            if (!placed) overflow.Add($"Address ({a.Kind.ToString().ToLowerInvariant()}): {ContactAdditions.Format(a)}");
        }

        string? website = null;
        foreach (var w in add.Websites)
        {
            if (!slots.HasWebsite && website is null) website = w;
            else overflow.Add($"Website: {w}");
        }

        T? Fill<T>(T? value, bool taken, string label) where T : class
        {
            if (value is null) return null;
            if (!taken) return value;
            overflow.Add($"{label}: {value}");
            return null;
        }

        var birthday = add.Birthday;
        if (birthday is not null && slots.HasBirthday)
        {
            overflow.Add($"Birthday: {ContactAdditions.Format(birthday)}");
            birthday = null;
        }
        var nameTaken = slots.HasName;
        var given = nameTaken ? null : add.GivenName;
        var surname = nameTaken ? null : add.Surname;
        if (nameTaken && (add.GivenName ?? add.Surname) is not null)
            overflow.Add($"Name in Gmail: {string.Join(' ', new[] { add.GivenName, add.Surname }.Where(s => s is not null))}");

        var placement = new OutlookPlacement
        {
            Emails = emails,
            MobilePhone = mobile,
            BusinessPhones = business,
            HomePhones = home,
            BusinessAddress = businessAddr,
            HomeAddress = homeAddr,
            OtherAddress = otherAddr,
            Website = website,
            Birthday = birthday,
            GivenName = given,
            Surname = surname,
            Nickname = Fill(add.Nickname, slots.HasNickname, "Nickname"),
            Company = Fill(add.Company, slots.HasCompany, "Company"),
            JobTitle = Fill(add.JobTitle, slots.HasJobTitle, "Job title"),
        };

        if (add.Notes is not null) overflow.Add(add.Notes);
        return placement with
        {
            NotesToAppend = overflow.Count == 0
                ? null
                : $"--- Added from Gmail by ContactSync, {now.ToLocalTime().ToString("MMMM d, yyyy", CultureInfo.InvariantCulture)} ---\n" + string.Join('\n', overflow),
        };
    }

    /// <summary>Slot usage of a contact in the canonical model (as read from Outlook).</summary>
    public static OutlookSlots SlotsOf(Contact c) => new()
    {
        Emails = c.Emails.Count,
        HasMobile = c.Phones.Any(p => p.Kind == PhoneKind.Mobile),
        BusinessPhones = c.Phones.Count(p => p.Kind == PhoneKind.Work),
        HomePhones = c.Phones.Count(p => p.Kind == PhoneKind.Home),
        HasBusinessAddress = c.Addresses.Any(a => a.Kind == AddressKind.Work),
        HasHomeAddress = c.Addresses.Any(a => a.Kind == AddressKind.Home),
        HasOtherAddress = c.Addresses.Any(a => a.Kind == AddressKind.Other),
        HasWebsite = c.Websites.Count > 0,
        HasBirthday = c.Birthday is not null,
        HasName = c.GivenName is not null || c.Surname is not null,
        HasNickname = c.Nickname is not null,
        HasCompany = c.Company is not null,
        HasJobTitle = c.JobTitle is not null,
    };

    /// <summary>The contact with this placement applied (used by the test-mode file source; Graph patches the same slots).</summary>
    public Contact ApplyTo(Contact c)
    {
        var phones = c.Phones.ToList();
        if (MobilePhone is not null) phones.Add(new PhoneNumber(MobilePhone, PhoneKind.Mobile));
        phones.AddRange(BusinessPhones.Select(p => new PhoneNumber(p, PhoneKind.Work)));
        phones.AddRange(HomePhones.Select(p => new PhoneNumber(p, PhoneKind.Home)));
        var addresses = c.Addresses.ToList();
        if (BusinessAddress is not null) addresses.Add(BusinessAddress with { Kind = AddressKind.Work });
        if (HomeAddress is not null) addresses.Add(HomeAddress with { Kind = AddressKind.Home });
        if (OtherAddress is not null) addresses.Add(OtherAddress with { Kind = AddressKind.Other });
        return c with
        {
            Emails = c.Emails.Concat(Emails.Select(e => new EmailAddress(e))).ToList(),
            Phones = phones,
            Addresses = addresses,
            Websites = Website is null ? c.Websites : [.. c.Websites, Website],
            Birthday = c.Birthday ?? Birthday,
            GivenName = c.GivenName ?? GivenName,
            Surname = c.Surname ?? Surname,
            DisplayName = c.GivenName is null && c.Surname is null && (GivenName ?? Surname) is not null
                ? string.Join(' ', new[] { GivenName, Surname }.Where(s => s is not null))
                : c.DisplayName,
            Nickname = c.Nickname ?? Nickname,
            Company = c.Company ?? Company,
            JobTitle = c.JobTitle ?? JobTitle,
            Notes = AppendNotes(c.Notes, NotesToAppend),
        };
    }

    /// <summary>Joins existing notes and the appended block with a blank line.</summary>
    public static string? AppendNotes(string? existing, string? append) =>
        append is null ? existing
        : string.IsNullOrWhiteSpace(existing) ? append
        : existing.TrimEnd() + "\n\n" + append;

    /// <summary>Outlook slots in order of preference: m = mobile, b = business, h = home. Fax and pager have no slot.</summary>
    private static string PreferredSlots(PhoneKind kind) => kind switch
    {
        PhoneKind.Mobile => "mhb",
        PhoneKind.Work or PhoneKind.Main => "bh",
        PhoneKind.Home => "hb",
        // Unlabelled or custom-labelled numbers ("iPhone") are usually personal mobiles.
        PhoneKind.Other => "mhb",
        _ => "",
    };
}
