using ContactSync.Core.Model;

namespace ContactSync.Core.Matching;

/// <summary>
/// What a Gmail contact has that its Outlook twin doesn't, i.e. what a merge copies into Outlook.
/// Only fields the sync writes to Gmail matter here: anything else on the Gmail contact (photo, starred,
/// the user's own labels) is either kept when the contact is adopted or isn't touched by the sync at all.
/// </summary>
public sealed record ContactAdditions
{
    public IReadOnlyList<EmailAddress> Emails { get; init; } = [];
    public IReadOnlyList<PhoneNumber> Phones { get; init; } = [];
    public IReadOnlyList<PostalAddress> Addresses { get; init; } = [];
    public IReadOnlyList<string> Websites { get; init; } = [];
    public PartialDate? Birthday { get; init; }
    public string? GivenName { get; init; }
    public string? Surname { get; init; }
    public string? Nickname { get; init; }
    public string? Company { get; init; }
    public string? JobTitle { get; init; }
    /// <summary>The Gmail contact's notes, when Outlook's notes don't already contain them.</summary>
    public string? Notes { get; init; }

    public static readonly ContactAdditions None = new();

    public bool IsEmpty =>
        Emails.Count == 0 && Phones.Count == 0 && Addresses.Count == 0 && Websites.Count == 0 && Birthday is null &&
        GivenName is null && Surname is null && Nickname is null && Company is null && JobTitle is null && Notes is null;

    /// <summary>One line per addition, for the review window.</summary>
    public IReadOnlyList<string> Describe()
    {
        var lines = new List<string>();
        if (GivenName is not null || Surname is not null) lines.Add($"Name: {string.Join(' ', new[] { GivenName, Surname }.Where(s => s is not null))}");
        lines.AddRange(Phones.Select(p => $"Phone ({Describe(p.Kind)}): {p.Number}"));
        lines.AddRange(Emails.Select(e => $"Email: {e.Address}"));
        lines.AddRange(Addresses.Select(a => $"Address ({a.Kind.ToString().ToLowerInvariant()}): {Format(a)}"));
        lines.AddRange(Websites.Select(w => $"Website: {w}"));
        if (Birthday is { } b) lines.Add($"Birthday: {Format(b)}");
        if (Nickname is not null) lines.Add($"Nickname: {Nickname}");
        if (Company is not null) lines.Add($"Company: {Company}");
        if (JobTitle is not null) lines.Add($"Job title: {JobTitle}");
        if (Notes is not null) lines.Add($"Notes: {(Notes.Length > 60 ? Notes[..59] + "…" : Notes).Replace('\n', ' ')}");
        return lines;
    }

    public static string Describe(PhoneKind kind) => kind switch
    {
        PhoneKind.WorkFax => "work fax",
        PhoneKind.HomeFax => "home fax",
        _ => kind.ToString().ToLowerInvariant(),
    };

    public static string Format(PostalAddress a) =>
        string.Join(", ", new[] { a.Street?.Replace('\n', ' '), a.City, a.Region, a.PostalCode, a.Country }.Where(s => !string.IsNullOrWhiteSpace(s)));

    public static string Format(PartialDate d) =>
        new DateTime(d.Year ?? 2000, d.Month, d.Day).ToString(d.Year is null ? "MMMM d" : "MMMM d, yyyy", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>These additions minus anything <paramref name="current"/> already has. Sources call this on the
    /// contact as it is right before writing, so a retried or repeated merge doesn't add things twice.</summary>
    public ContactAdditions Except(Contact current) => Compute(current, new Contact
    {
        SourceId = "",
        GivenName = GivenName,
        Surname = Surname,
        Nickname = Nickname,
        Company = Company,
        JobTitle = JobTitle,
        Emails = Emails,
        Phones = Phones,
        Addresses = Addresses,
        Websites = Websites,
        Birthday = Birthday,
        Notes = Notes,
    });

    /// <summary>What <paramref name="gmail"/> would add to <paramref name="outlook"/>.</summary>
    public static ContactAdditions Compute(Contact outlook, Contact gmail)
    {
        var o = ContactNormalizer.Normalize(outlook);
        var g = ContactNormalizer.Normalize(gmail);

        var emails = new HashSet<string>(o.Emails.Select(e => e.Address), StringComparer.OrdinalIgnoreCase);
        var phones = new HashSet<string>(o.Phones.Select(p => PhoneMatching.LooseKey(p.Number)), StringComparer.Ordinal);
        var sites = new HashSet<string>(o.Websites.Select(SiteKey), StringComparer.OrdinalIgnoreCase);
        var addresses = o.Addresses.Select(AddressKey).ToHashSet(StringComparer.Ordinal);
        var outlookHasName = o.GivenName is not null || o.Surname is not null;

        return new ContactAdditions
        {
            Emails = g.Emails.Where(e => emails.Add(e.Address)).ToList(),
            Phones = g.Phones.Where(p => phones.Add(PhoneMatching.LooseKey(p.Number))).ToList(),
            Addresses = g.Addresses.Where(a => addresses.Add(AddressKey(a))).ToList(),
            Websites = g.Websites.Where(w => sites.Add(SiteKey(w))).ToList(),
            Birthday = o.Birthday is null ? g.Birthday : null,
            GivenName = outlookHasName ? null : g.GivenName,
            Surname = outlookHasName ? null : g.Surname,
            Nickname = o.Nickname is null && g.Nickname is not null && !SameText(g.Nickname, g.GivenName) ? g.Nickname : null,
            Company = o.Company is null ? g.Company : null,
            JobTitle = o.JobTitle is null ? g.JobTitle : null,
            Notes = g.Notes is not null && (o.Notes is null || !o.Notes.Contains(g.Notes, StringComparison.OrdinalIgnoreCase)) ? g.Notes : null,
        };
    }

    private static bool SameText(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string SiteKey(string url)
    {
        var s = url.Trim().ToLowerInvariant();
        foreach (var prefix in new[] { "https://", "http://" }) if (s.StartsWith(prefix, StringComparison.Ordinal)) s = s[prefix.Length..];
        if (s.StartsWith("www.", StringComparison.Ordinal)) s = s[4..];
        return s.TrimEnd('/');
    }

    /// <summary>Street + postal code (or city) ignoring case and punctuation; the address kind doesn't matter.</summary>
    private static string AddressKey(PostalAddress a) =>
        $"{NameMatching.Clean(a.Street)}|{NameMatching.Clean(a.PostalCode) ?? NameMatching.Clean(a.City)}";
}
