using System.Globalization;

namespace ContactSync.Core.Model;

/// <summary>
/// What an Outlook contact can hold. Gmail contacts can have any number of phones, emails and addresses;
/// Outlook (through Microsoft Graph) has fixed slots: 3 emails, 1 mobile, 2 business and 2 home phones,
/// one work/home/other address, one website, and a birthday only when it has a year.
///
/// <see cref="Project"/> is the single definition of how a contact is fitted into those slots. Writes to Outlook
/// send exactly the projected contact, and changes on the Outlook side are always detected by comparing in
/// projected form. So a detail Outlook can't hold is never mistaken for one that was deleted in Outlook, and the
/// two sides can't keep undoing each other's changes.
/// </summary>
public static class OutlookShape
{
    public const int MaxEmails = 3;
    public const int MaxBusinessPhones = 2;
    public const int MaxHomePhones = 2;

    /// <summary>The contact as Outlook would store it, in the order Graph reads it back (mobile, business, home phones;
    /// work, home, other addresses). Idempotent: projecting a projected contact changes nothing.</summary>
    public static Contact Project(Contact contact) => Fit(contact, overflow: null);

    /// <summary>Human-readable details of <paramref name="contact"/> that Outlook can't hold.</summary>
    public static IReadOnlyList<string> Overflow(Contact contact)
    {
        var overflow = new List<string>();
        Fit(contact, overflow);
        return overflow;
    }

    private static Contact Fit(Contact contact, List<string>? overflow)
    {
        var c = ContactNormalizer.Normalize(contact);

        var emails = c.Emails.Take(MaxEmails).ToList();
        overflow?.AddRange(c.Emails.Skip(MaxEmails).Select(e => $"Email: {e.Address}"));

        string? mobile = null;
        var business = new List<string>();
        var home = new List<string>();
        foreach (var p in c.Phones)
        {
            var placed = false;
            foreach (var slot in PreferredSlots(p.Kind))
            {
                switch (slot)
                {
                    case 'm' when mobile is null:
                        mobile = p.Number; placed = true; break;
                    case 'b' when business.Count < MaxBusinessPhones:
                        business.Add(p.Number); placed = true; break;
                    case 'h' when home.Count < MaxHomePhones:
                        home.Add(p.Number); placed = true; break;
                }
                if (placed) break;
            }
            if (!placed) overflow?.Add($"Phone ({DescribeKind(p.Kind)}): {p.Number}");
        }
        var phones = new List<PhoneNumber>();
        if (mobile is not null) phones.Add(new PhoneNumber(mobile, PhoneKind.Mobile));
        phones.AddRange(business.Select(n => new PhoneNumber(n, PhoneKind.Work)));
        phones.AddRange(home.Select(n => new PhoneNumber(n, PhoneKind.Home)));

        PostalAddress? work = null, homeAddress = null, other = null;
        foreach (var a in c.Addresses)
        {
            var placed = false;
            foreach (var slot in a.Kind switch { AddressKind.Work => "wo", AddressKind.Home => "ho", _ => "ohw" })
            {
                if (slot == 'w' && work is null) { work = a with { Kind = AddressKind.Work }; placed = true; }
                else if (slot == 'h' && homeAddress is null) { homeAddress = a with { Kind = AddressKind.Home }; placed = true; }
                else if (slot == 'o' && other is null) { other = a with { Kind = AddressKind.Other }; placed = true; }
                if (placed) break;
            }
            if (!placed) overflow?.Add($"Address ({a.Kind.ToString().ToLowerInvariant()}): {FormatAddress(a)}");
        }
        var addresses = new[] { work, homeAddress, other }.OfType<PostalAddress>().ToList();

        overflow?.AddRange(c.Websites.Skip(1).Select(w => $"Website: {w}"));

        var birthday = c.Birthday;
        if (birthday is { Year: null })
        {
            overflow?.Add($"Birthday without a year: {new DateTime(2000, birthday.Month, birthday.Day).ToString("MMMM d", CultureInfo.InvariantCulture)}");
            birthday = null;
        }

        return c with
        {
            // Outlook shows contacts by display name; give a contact that only has name parts one, so the stored
            // contact matches what was sent.
            DisplayName = c.DisplayName ?? ComposedName(c),
            Emails = emails,
            Phones = phones,
            Addresses = addresses,
            Websites = c.Websites.Take(1).ToList(),
            Birthday = birthday,
        };
    }

    private static string? ComposedName(Contact c)
    {
        var name = string.Join(' ', new[] { c.GivenName, c.MiddleName, c.Surname }.Where(s => s is not null));
        return name.Length == 0 ? null : name;
    }

    /// <summary>Outlook phone slots in order of preference: m = mobile, b = business, h = home. Fax and pager have no
    /// slot in Graph v1.0.</summary>
    private static string PreferredSlots(PhoneKind kind) => kind switch
    {
        PhoneKind.Mobile => "mhb",
        PhoneKind.Work or PhoneKind.Main => "bh",
        PhoneKind.Home => "hb",
        // Unlabelled or custom-labelled numbers ("iPhone") are usually personal mobiles.
        PhoneKind.Other => "mhb",
        _ => "",
    };

    private static string DescribeKind(PhoneKind kind) => kind switch
    {
        PhoneKind.WorkFax => "work fax",
        PhoneKind.HomeFax => "home fax",
        _ => kind.ToString().ToLowerInvariant(),
    };

    private static string FormatAddress(PostalAddress a) =>
        string.Join(", ", new[] { a.Street?.Replace('\n', ' '), a.City, a.Region, a.PostalCode, a.Country }.Where(s => !string.IsNullOrWhiteSpace(s)));
}
