using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ContactSync.Core.Model;

/// <summary>
/// Hashes the synced content of a contact. The hash is stored on the Google contact (clientData)
/// and in local state; a change in hash means "Outlook changed, push an update".
/// </summary>
public static class ContentHasher
{
    /// <summary>
    /// Bump when the Outlook→Google mapping changes in a way that should rewrite every managed
    /// contact (e.g. a newly mapped field). Every hash changes, so the next sync updates everything once.
    /// </summary>
    public const int MappingVersion = 1;

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = false };

    public static string Compute(Contact contact)
    {
        var c = ContactNormalizer.Normalize(contact);
        // SourceId is identity, not content, so it's excluded. Property order is fixed by this anonymous type.
        var canonical = new
        {
            v = MappingVersion,
            c.FolderPath,
            c.Prefix, c.GivenName, c.MiddleName, c.Surname, c.Suffix, c.DisplayName, c.Nickname,
            c.Company, c.JobTitle, c.Department,
            Emails = c.Emails.Select(e => e.Address),
            Phones = c.Phones.Select(p => new { p.Number, Kind = p.Kind.ToString() }),
            Addresses = c.Addresses.Select(a => new { Kind = a.Kind.ToString(), a.Street, a.City, a.Region, a.PostalCode, a.Country }),
            c.Websites,
            Birthday = c.Birthday is null ? null : $"{c.Birthday.Year?.ToString("D4") ?? "----"}-{c.Birthday.Month:D2}-{c.Birthday.Day:D2}",
            c.Notes,
            c.Categories,
        };
        var json = JsonSerializer.Serialize(canonical, Options);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToHexStringLower(bytes)[..32];
    }
}
