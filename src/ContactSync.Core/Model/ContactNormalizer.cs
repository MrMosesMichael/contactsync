namespace ContactSync.Core.Model;

/// <summary>
/// Puts a contact into canonical form: trimmed strings, empty values removed, duplicate
/// emails/phones/categories dropped. Sources must normalize before hashing so that
/// insignificant differences (trailing spaces, empty entries) never cause spurious updates.
/// </summary>
public static class ContactNormalizer
{
    public static Contact Normalize(Contact c) => c with
    {
        FolderPath = Clean(c.FolderPath),
        Prefix = Clean(c.Prefix),
        GivenName = Clean(c.GivenName),
        MiddleName = Clean(c.MiddleName),
        Surname = Clean(c.Surname),
        Suffix = Clean(c.Suffix),
        DisplayName = Clean(c.DisplayName),
        Nickname = Clean(c.Nickname),
        Company = Clean(c.Company),
        JobTitle = Clean(c.JobTitle),
        Department = Clean(c.Department),
        Notes = CleanMultiline(c.Notes),
        Emails = c.Emails
            .Select(e => Clean(e.Address))
            .OfType<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(a => new EmailAddress(a))
            .ToList(),
        Phones = c.Phones
            .Select(p => (Number: Clean(p.Number), p.Kind))
            .Where(p => p.Number is not null)
            .DistinctBy(p => (DigitsOnly(p.Number!), p.Kind))
            .Select(p => new PhoneNumber(p.Number!, p.Kind))
            .ToList(),
        Addresses = c.Addresses
            .Select(a => new PostalAddress(a.Kind, CleanMultiline(a.Street), Clean(a.City), Clean(a.Region), Clean(a.PostalCode), Clean(a.Country)))
            .Where(a => a.Street is not null || a.City is not null || a.Region is not null || a.PostalCode is not null || a.Country is not null)
            .Distinct()
            .ToList(),
        Websites = c.Websites.Select(Clean).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        Categories = c.Categories.Select(Clean).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
        Birthday = c.Birthday is { Month: >= 1 and <= 12, Day: >= 1 and <= 31 } ? c.Birthday : null,
    };

    internal static string? Clean(string? s)
    {
        if (s is null) return null;
        var t = string.Join(' ', s.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return t.Length == 0 ? null : t;
    }

    internal static string? CleanMultiline(string? s)
    {
        if (s is null) return null;
        var lines = s.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n').Select(l => l.TrimEnd());
        var t = string.Join('\n', lines).Trim();
        return t.Length == 0 ? null : t;
    }

    public static string DigitsOnly(string s) => new(s.Where(char.IsDigit).ToArray());
}
