using ContactSync.Core.Model;

namespace ContactSync.Core.Matching;

public enum MatchStrength
{
    /// <summary>Same name, or a shared email/phone where the names don't contradict it. Safe to merge in bulk.</summary>
    Likely,
    /// <summary>Worth a look: name alone, or a shared email/phone with different names (an office line, an assistant).</summary>
    Possible,
}

/// <summary>A Gmail-only contact that looks like the same person as an Outlook contact.</summary>
/// <param name="AlreadyInGmail">The Outlook contact already has a synced copy in Gmail, so merging removes this
/// Gmail-only duplicate. Otherwise merging adopts this Gmail contact as the synced copy.</param>
public sealed record DuplicateCandidate(
    Contact Outlook,
    TargetContact Gmail,
    MatchStrength Strength,
    IReadOnlyList<string> Reasons,
    ContactAdditions Additions,
    bool AlreadyInGmail)
{
    public MatchKey Key => new(Gmail.ResourceName, Outlook.SourceId);
}

public readonly record struct MatchKey(string GmailResourceName, string SourceId);

public enum MatchDecisionKind
{
    /// <summary>Same person; the details of the sync's master side win (Outlook, or Gmail for Gmail → Outlook). The
    /// only merge kind that's stored: the others are carried out when the review is saved and then stored as this.</summary>
    Merge,
    /// <summary>Different people. Never suggest this pair again.</summary>
    NotDuplicate,
    /// <summary>Same person; keep the Outlook contact's details.</summary>
    KeepOutlook,
    /// <summary>Same person; keep the Gmail contact's details.</summary>
    KeepGmail,
    /// <summary>Same person; keep everything either contact has.</summary>
    Combine,
}

public static class MatchDecisionKindExtensions
{
    public static bool IsMerge(this MatchDecisionKind kind) => kind != MatchDecisionKind.NotDuplicate;
}

public sealed record MatchDecision(string GmailResourceName, string SourceId, MatchDecisionKind Kind, DateTimeOffset DecidedUtc)
{
    public MatchKey Key => new(GmailResourceName, SourceId);
}

/// <summary>
/// Finds Gmail-only contacts that are probably the same people as Outlook contacts.
/// Candidates come from exact keys (email, phone, normalized name, nickname-normalized name), so the cost
/// stays linear in the number of contacts; fuzzy name similarity only grades pairs that a key already found.
/// </summary>
public static class DuplicateMatcher
{
    public static IReadOnlyList<DuplicateCandidate> Find(
        IReadOnlyList<Contact> outlook,
        IReadOnlyList<TargetContact> gmail,
        IReadOnlyCollection<MatchDecision> decisions)
    {
        var decided = decisions.Select(d => d.Key).ToHashSet();
        var decidedGmail = decisions.Where(d => d.Kind == MatchDecisionKind.Merge).Select(d => d.GmailResourceName).ToHashSet(StringComparer.Ordinal);
        var managedSources = gmail.Where(t => t.IsManaged).Select(t => t.ManagedSourceId!).ToHashSet(StringComparer.Ordinal);

        var byEmail = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        var byPhone = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var byName = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var names = new NameKey[outlook.Count];
        for (var i = 0; i < outlook.Count; i++)
        {
            var o = outlook[i];
            foreach (var e in o.Emails) Add(byEmail, e.Address, i);
            foreach (var p in o.Phones) if (PhoneMatching.Key(p.Number) is { } k) Add(byPhone, k, i);
            names[i] = NameMatching.KeyOf(o);
            foreach (var k in NameLookupKeys(names[i])) Add(byName, k, i);
        }

        var result = new List<DuplicateCandidate>();
        foreach (var g in gmail)
        {
            if (g.IsManaged || decidedGmail.Contains(g.ResourceName)) continue;

            var gName = NameMatching.KeyOf(g.Data);
            var sharedEmail = new Dictionary<int, string>();
            var sharedPhone = new Dictionary<int, string>();
            var personalPhone = new HashSet<int>(); // pairs sharing a number that isn't an office line
            var nameHits = new HashSet<int>();
            foreach (var e in g.Data.Emails)
                if (byEmail.TryGetValue(e.Address, out var hits)) foreach (var i in hits) sharedEmail.TryAdd(i, e.Address);
            foreach (var p in g.Data.Phones)
            {
                if (PhoneMatching.Key(p.Number) is not { } k || !byPhone.TryGetValue(k, out var hits)) continue;
                foreach (var i in hits)
                {
                    sharedPhone.TryAdd(i, p.Number);
                    if (!IsOfficeLine(k, p, outlook[i], hits.Count)) personalPhone.Add(i);
                }
            }
            foreach (var k in NameLookupKeys(gName))
                if (byName.TryGetValue(k, out var hits)) nameHits.UnionWith(hits);

            // Best Outlook match for this Gmail contact.
            DuplicateCandidate? best = null;
            var bestScore = 0;
            foreach (var i in sharedEmail.Keys.Concat(sharedPhone.Keys).Concat(nameHits).Distinct())
            {
                var o = outlook[i];
                if (decided.Contains(new MatchKey(g.ResourceName, o.SourceId))) continue;

                var relation = NameMatching.Compare(names[i], gName);
                var hasEmail = sharedEmail.TryGetValue(i, out var email);
                var hasPhone = sharedPhone.TryGetValue(i, out var phone);
                if (!hasEmail && !hasPhone && relation is not (NameRelation.Same or NameRelation.Similar)) continue;
                // Colleagues share the office number: a shared office line alone doesn't make different names one person.
                if (!hasEmail && relation is NameRelation.Different && !personalPhone.Contains(i)) continue;

                var reasons = new List<string>();
                if (hasEmail) reasons.Add($"Same email ({email})");
                if (hasPhone) reasons.Add($"Same phone number ({phone})");
                reasons.Add(relation switch
                {
                    NameRelation.Same => "Same name",
                    NameRelation.Similar => $"Similar name ({o.BestName} / {g.Data.BestName})",
                    NameRelation.Different => $"Different names ({o.BestName} / {g.Data.BestName})",
                    _ => "One of them has no name",
                });

                var strength = (hasEmail || hasPhone) switch
                {
                    true when relation is NameRelation.Different => MatchStrength.Possible,
                    true => MatchStrength.Likely,
                    false when relation is NameRelation.Same && !ConflictingIdentifiers(o, g.Data) => MatchStrength.Likely,
                    _ => MatchStrength.Possible,
                };
                if (!hasEmail && !hasPhone && ConflictingIdentifiers(o, g.Data))
                    reasons.Add("Their emails and phone numbers are all different");

                var score = (hasEmail ? 4 : 0) + (hasPhone ? 4 : 0) + relation switch
                {
                    NameRelation.Same => 3,
                    NameRelation.Similar => 2,
                    NameRelation.Unknown => 1,
                    _ => -3,
                };
                if (best is not null && score <= bestScore) continue;
                bestScore = score;
                best = new DuplicateCandidate(o, g, strength, reasons, ContactAdditions.Compute(o, g.Data), managedSources.Contains(o.SourceId));
            }
            if (best is not null) result.Add(best);
        }

        return result
            .OrderBy(c => c.Strength)
            .ThenBy(c => c.Outlook.BestName, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// A shared number that says nothing about who the person is: marked Work, Main or Work fax on either side, or
    /// on more than one Outlook contact (a switchboard everyone at a company lists).
    /// </summary>
    private static bool IsOfficeLine(string key, PhoneNumber gmailPhone, Contact outlook, int outlookContactsWithIt) =>
        outlookContactsWithIt > 1
        || IsOfficeKind(gmailPhone.Kind)
        || outlook.Phones.Any(p => IsOfficeKind(p.Kind) && PhoneMatching.Key(p.Number) == key);

    private static bool IsOfficeKind(PhoneKind kind) => kind is PhoneKind.Work or PhoneKind.Main or PhoneKind.WorkFax;

    /// <summary>Both have emails (or both have phones) and none are shared: likely two people with the same name.
    /// Only called for pairs with no shared email or phone.</summary>
    private static bool ConflictingIdentifiers(Contact a, Contact b)
    {
        var emailsConflict = a.Emails.Count > 0 && b.Emails.Count > 0;
        var aPhones = a.Phones.Select(p => PhoneMatching.Key(p.Number)).OfType<string>().ToHashSet();
        var bPhones = b.Phones.Select(p => PhoneMatching.Key(p.Number)).OfType<string>().ToList();
        var phonesConflict = aPhones.Count > 0 && bPhones.Count > 0 && !bPhones.Any(aPhones.Contains);
        return emailsConflict || phonesConflict;
    }

    private static IEnumerable<string> NameLookupKeys(NameKey n)
    {
        if (n.Full is { } full) yield return "f:" + full;
        if (n.Last is { } last && n.First is { } first)
        {
            yield return $"n:{NameMatching.Canonical(first)}|{last}";
            // Same surname and initial: catches "J Smith" / "John Smith"; Compare() decides whether the names really agree.
            yield return $"s:{first[0]}|{last}";
        }
    }

    private static void Add(Dictionary<string, List<int>> index, string key, int i)
    {
        if (!index.TryGetValue(key, out var list)) index[key] = list = [];
        if (list.Count == 0 || list[^1] != i) list.Add(i);
    }
}
