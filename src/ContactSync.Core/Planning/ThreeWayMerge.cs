using ContactSync.Core.Matching;
using ContactSync.Core.Model;

namespace ContactSync.Core.Planning;

/// <summary>
/// Merges two edited versions of a contact against the version both started from. Outlook's version is compared
/// with the base fitted to Outlook's slots (<see cref="OutlookShape.Project"/>), so a detail the base has but Outlook
/// can't hold counts as untouched in Outlook, not deleted.
/// </summary>
public static class ThreeWayMerge
{
    public static (Contact Result, IReadOnlyList<FieldConflict> Conflicts) Merge(Contact @base, Contact outlook, Contact gmail, bool gmailWins)
    {
        var b = ContactNormalizer.Normalize(@base);
        var pb = OutlookShape.Project(b);
        var o = ContactNormalizer.Normalize(outlook);
        var g = ContactNormalizer.Normalize(gmail);
        var conflicts = new List<FieldConflict>();
        var winner = gmailWins ? "Gmail" : "Outlook";

        T? One<T>(string field, Func<Contact, T?> get, Func<T, string>? show = null)
        {
            var (bv, pbv, ov, gv) = (get(b), get(pb), get(o), get(g));
            var outlookChanged = !Equals(ov, pbv);
            var gmailChanged = !Equals(gv, bv);
            if (!outlookChanged && !gmailChanged) return bv;
            if (!gmailChanged) return ov;
            if (!outlookChanged || Equals(ov, gv)) return gv;
            var (kept, dropped) = gmailWins ? (gv, ov) : (ov, gv);
            string? Show(T? v) => v is null ? null : show is null ? v.ToString() : show(v);
            conflicts.Add(new FieldConflict(field, Show(kept), Show(dropped), winner));
            return kept;
        }

        List<T> Many<T>(string field, Func<Contact, IReadOnlyList<T>> get, Func<T, string> key, Func<T, string> show) where T : notnull
        {
            static Dictionary<string, T> ByKey(IEnumerable<T> items, Func<T, string> key)
            {
                var d = new Dictionary<string, T>(StringComparer.OrdinalIgnoreCase);
                foreach (var i in items) d.TryAdd(key(i), i);
                return d;
            }
            var (bl, pbl, ol, gl) = (get(b), get(pb), get(o), get(g));
            var (bd, pbd, od, gd) = (ByKey(bl, key), ByKey(pbl, key), ByKey(ol, key), ByKey(gl, key));

            // Base order first, so unchanged contacts keep their order; then additions, winner's first.
            var keys = bl.Select(key)
                .Concat((gmailWins ? gl : ol).Select(key))
                .Concat((gmailWins ? ol : gl).Select(key))
                .Distinct(StringComparer.OrdinalIgnoreCase);
            var result = new List<T>();
            foreach (var k in keys)
            {
                bd.TryGetValue(k, out var bv);
                pbd.TryGetValue(k, out var pbv);
                od.TryGetValue(k, out var ov);
                gd.TryGetValue(k, out var gv);
                var outlookChanged = !Equals(ov, pbv);
                var gmailChanged = !Equals(gv, bv);
                T? pick;
                if (!outlookChanged && !gmailChanged) pick = bv;
                else if (!gmailChanged) pick = ov;
                else if (!outlookChanged || Equals(ov, gv)) pick = gv;
                else if (ov is null || gv is null) pick = ov ?? gv; // removed on one side, changed on the other: keep the change
                else
                {
                    var (kept, dropped) = gmailWins ? (gv, ov) : (ov, gv);
                    conflicts.Add(new FieldConflict(field, show(kept), show(dropped), winner));
                    pick = kept;
                }
                if (pick is not null) result.Add(pick);
            }
            return result;
        }

        var merged = b with
        {
            Prefix = One("Prefix", c => c.Prefix),
            GivenName = One("First name", c => c.GivenName),
            MiddleName = One("Middle name", c => c.MiddleName),
            Surname = One("Last name", c => c.Surname),
            Suffix = One("Suffix", c => c.Suffix),
            DisplayName = One("Display name", c => c.DisplayName),
            Nickname = One("Nickname", c => c.Nickname),
            Company = One("Company", c => c.Company),
            JobTitle = One("Job title", c => c.JobTitle),
            Department = One("Department", c => c.Department),
            Birthday = One("Birthday", c => c.Birthday, ContactAdditions.Format),
            Notes = One("Notes", c => c.Notes),
            Emails = Many("Email", c => c.Emails, e => e.Address, e => e.Address),
            Phones = Many("Phone", c => c.Phones, p => PhoneMatching.LooseKey(p.Number), p => $"{p.Number} ({ContactAdditions.Describe(p.Kind)})"),
            Addresses = Many("Address", c => c.Addresses, ContactAdditions.AddressKey, a => $"{a.Kind}: {ContactAdditions.Format(a)}"),
            Websites = Many("Website", c => c.Websites, ContactAdditions.SiteKey, w => w),
            Categories = Many("Label", c => c.Categories, c => c, c => c),
        };
        return (ContactNormalizer.Normalize(merged), conflicts);
    }
}
