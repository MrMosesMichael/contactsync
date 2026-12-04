namespace ContactSync.Core.Model;

/// <summary>Gmail label names with a special meaning to ContactSync.</summary>
public static class GmailLabels
{
    /// <summary>Put on every contact ContactSync copies from Outlook to Gmail.</summary>
    public const string Managed = "From Outlook";

    /// <summary>
    /// Names of Gmail's built-in groups. Outlook contacts imported from a Google export carry them as categories;
    /// as labels they'd only make confusing look-alikes ("starred" next to the real star), and every synced
    /// contact is in My Contacts anyway. So they're never created or applied as labels, nor copied to Outlook.
    /// </summary>
    public static readonly IReadOnlySet<string> Reserved =
        new HashSet<string>(["myContacts", "My Contacts", "starred"], StringComparer.OrdinalIgnoreCase);

    /// <summary>The Outlook categories a Gmail contact's labels become: everything except ContactSync's own label,
    /// the built-in names and the label that only marks contacts for syncing.</summary>
    public static IReadOnlyList<string> ToOutlookCategories(IEnumerable<string> labels, string? scopeLabel) =>
        labels
            .Where(l => !string.Equals(l, Managed, StringComparison.OrdinalIgnoreCase)
                        && !Reserved.Contains(l)
                        && !string.Equals(l, scopeLabel, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
}
