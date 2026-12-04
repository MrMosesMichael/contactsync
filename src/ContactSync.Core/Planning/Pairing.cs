using ContactSync.Core.Abstractions;
using ContactSync.Core.Model;

namespace ContactSync.Core.Planning;

public sealed record ContactPair(Contact Outlook, TargetContact Gmail);

/// <summary>
/// Which Outlook contact goes with which Gmail contact. Identity comes from markers on the contacts themselves, so a
/// lost or stale local database can't cause duplicates: ContactSync's link marker on an Outlook contact names its
/// Gmail contact, and a Gmail contact synced from Outlook carries the Outlook ID. The local link table only breaks
/// ties.
/// </summary>
/// <param name="ExtraOutlook">Outlook contacts whose marker names a Gmail contact already paired with another Outlook
/// contact: extra copies, e.g. from an interrupted run.</param>
/// <param name="DanglingOutlook">Outlook contacts whose marker names a Gmail contact that no longer exists.</param>
/// <param name="ExtraGmail">Gmail contacts carrying the ID of an Outlook contact that's paired with another Gmail contact.</param>
public sealed record Pairing(
    IReadOnlyList<ContactPair> Pairs,
    IReadOnlyList<Contact> UnpairedOutlook,
    IReadOnlyList<TargetContact> UnpairedGmail,
    IReadOnlyList<Contact> ExtraOutlook,
    IReadOnlyList<Contact> DanglingOutlook,
    IReadOnlyList<TargetContact> ExtraGmail)
{
    public static Pairing Build(IReadOnlyList<Contact> outlook, IReadOnlyList<TargetContact> gmail, IReadOnlyDictionary<string, LinkState> links)
    {
        var outlookById = new Dictionary<string, Contact>(StringComparer.Ordinal);
        foreach (var o in outlook) outlookById.TryAdd(o.SourceId, o);
        var gmailByName = new Dictionary<string, TargetContact>(StringComparer.Ordinal);
        foreach (var g in gmail) gmailByName.TryAdd(g.ResourceName, g);

        var gmailFor = new Dictionary<string, TargetContact>(StringComparer.Ordinal); // Outlook ID → Gmail
        var outlookFor = new Dictionary<string, Contact>(StringComparer.Ordinal);     // Gmail name → Outlook

        void TryPair(Contact o, TargetContact g)
        {
            if (gmailFor.ContainsKey(o.SourceId) || outlookFor.ContainsKey(g.ResourceName)) return;
            gmailFor[o.SourceId] = g;
            outlookFor[g.ResourceName] = o;
        }

        // 1. Pairs both the local record and a marker agree on. 2. Outlook markers. 3. Gmail markers.
        foreach (var o in outlookById.Values.OrderBy(o => o.SourceId, StringComparer.Ordinal))
            if (o.LinkedId is { } name && gmailByName.TryGetValue(name, out var g)
                && links.TryGetValue(o.SourceId, out var l) && l.ResourceName == name)
                TryPair(o, g);
        foreach (var g in gmailByName.Values.OrderBy(g => g.ResourceName, StringComparer.Ordinal))
            if (g.ManagedSourceId is { } id && outlookById.TryGetValue(id, out var o)
                && links.TryGetValue(id, out var l) && l.ResourceName == g.ResourceName)
                TryPair(o, g);
        foreach (var o in outlookById.Values.OrderBy(o => o.SourceId, StringComparer.Ordinal))
            if (o.LinkedId is { } name && gmailByName.TryGetValue(name, out var g))
                TryPair(o, g);
        foreach (var g in gmailByName.Values.OrderBy(g => g.ResourceName, StringComparer.Ordinal))
            if (g.ManagedSourceId is { } id && outlookById.TryGetValue(id, out var o))
                TryPair(o, g);

        var pairs = outlookById.Values.Where(o => gmailFor.ContainsKey(o.SourceId)).Select(o => new ContactPair(o, gmailFor[o.SourceId])).ToList();
        var unpairedOutlook = new List<Contact>();
        var extraOutlook = new List<Contact>();
        var dangling = new List<Contact>();
        foreach (var o in outlookById.Values.Where(o => !gmailFor.ContainsKey(o.SourceId)))
        {
            if (o.LinkedId is null) unpairedOutlook.Add(o);
            else if (gmailByName.ContainsKey(o.LinkedId)) extraOutlook.Add(o);
            else dangling.Add(o);
        }
        var unpairedGmail = new List<TargetContact>();
        var extraGmail = new List<TargetContact>();
        foreach (var g in gmailByName.Values.Where(g => !outlookFor.ContainsKey(g.ResourceName)))
        {
            if (g.ManagedSourceId is { } id && gmailFor.ContainsKey(id)) extraGmail.Add(g);
            else unpairedGmail.Add(g);
        }
        return new Pairing(pairs, unpairedOutlook, unpairedGmail, extraOutlook, dangling, extraGmail);
    }
}
