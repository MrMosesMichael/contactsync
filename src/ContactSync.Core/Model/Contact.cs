using System.Text.Json.Serialization;

namespace ContactSync.Core.Model;

public enum PhoneKind { Mobile, Work, Home, WorkFax, HomeFax, Pager, Main, Other }

public enum AddressKind { Work, Home, Other }

public sealed record EmailAddress(string Address);

public sealed record PhoneNumber(string Number, PhoneKind Kind);

public sealed record PostalAddress(
    AddressKind Kind,
    string? Street,
    string? City,
    string? Region,
    string? PostalCode,
    string? Country);

/// <summary>A date that may lack a year (Outlook and Google both allow "May 10" birthdays).</summary>
public sealed record PartialDate(int? Year, int Month, int Day);

/// <summary>
/// Canonical, vendor-neutral contact. Outlook contacts are mapped into this shape, hashed,
/// and then mapped out to Google. Gmail-only contacts are also read into this shape so they
/// can appear in reports and in duplicate review.
/// </summary>
public sealed record Contact
{
    /// <summary>Stable ID in the system the contact came from (the Outlook immutable ID, or the Google resourceName for Gmail-only contacts).</summary>
    public required string SourceId { get; init; }

    /// <summary>Outlook folder path relative to the default Contacts folder, e.g. "Family/Kids". Null for the default folder.</summary>
    public string? FolderPath { get; init; }

    public string? Prefix { get; init; }
    public string? GivenName { get; init; }
    public string? MiddleName { get; init; }
    public string? Surname { get; init; }
    public string? Suffix { get; init; }
    public string? DisplayName { get; init; }
    public string? Nickname { get; init; }

    public string? Company { get; init; }
    public string? JobTitle { get; init; }
    public string? Department { get; init; }

    public IReadOnlyList<EmailAddress> Emails { get; init; } = [];
    public IReadOnlyList<PhoneNumber> Phones { get; init; } = [];
    public IReadOnlyList<PostalAddress> Addresses { get; init; } = [];
    public IReadOnlyList<string> Websites { get; init; } = [];

    public PartialDate? Birthday { get; init; }
    public string? Notes { get; init; }
    public IReadOnlyList<string> Categories { get; init; } = [];

    // ---- Metadata, not content: never hashed or compared. ----

    /// <summary>Outlook: ID of the folder the contact is in.</summary>
    public string? FolderId { get; init; }

    /// <summary>Outlook: the Gmail contact this one is linked to (ContactSync's marker on the Outlook contact),
    /// when Outlook writes are enabled. Null if it isn't linked or markers weren't read.</summary>
    public string? LinkedId { get; init; }

    /// <summary>When the contact was last changed, as its service reports it (used by "newest edit wins").</summary>
    public DateTimeOffset? ModifiedUtc { get; init; }

    /// <summary>Labels this contact should carry in Gmail (besides the managed "From Outlook" label): its folder path, then its categories.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> Labels
    {
        get
        {
            var labels = new List<string>();
            if (!string.IsNullOrWhiteSpace(FolderPath)) labels.Add(FolderPath);
            foreach (var c in Categories)
                if (!labels.Contains(c, StringComparer.OrdinalIgnoreCase)) labels.Add(c);
            return labels;
        }
    }

    /// <summary>Best human-readable name for logs, reports, and the review UI.</summary>
    [JsonIgnore]
    public string BestName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(DisplayName)) return DisplayName;
            var composed = string.Join(' ', new[] { GivenName, Surname }.Where(s => !string.IsNullOrWhiteSpace(s)));
            if (composed.Length > 0) return composed;
            if (!string.IsNullOrWhiteSpace(Company)) return Company;
            if (Emails.Count > 0) return Emails[0].Address;
            if (Phones.Count > 0) return Phones[0].Number;
            return "(no name)";
        }
    }
}
