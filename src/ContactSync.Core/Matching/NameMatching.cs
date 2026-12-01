using System.Globalization;
using System.Text;
using ContactSync.Core.Model;

namespace ContactSync.Core.Matching;

public enum NameRelation
{
    /// <summary>At least one side has no person or company name to compare.</summary>
    Unknown,
    /// <summary>Same name after normalization ("Dr. Robert Smith Jr." = "robert smith").</summary>
    Same,
    /// <summary>Same surname and an equivalent first name: nickname, initial, or a small spelling difference.</summary>
    Similar,
    /// <summary>Both have names and they don't look alike.</summary>
    Different,
}

/// <summary>A contact's name reduced to comparable parts.</summary>
/// <param name="First">Normalized first name, or null.</param>
/// <param name="Last">Normalized surname, or null.</param>
/// <param name="Full">Normalized full name (or company name for company-only contacts), or null.</param>
public sealed record NameKey(string? First, string? Last, string? Full)
{
    public bool IsEmpty => Full is null;
}

public static class NameMatching
{
    private static readonly HashSet<string> Titles =
        ["mr", "mrs", "ms", "miss", "mx", "dr", "prof", "rev", "sir", "dame", "hon", "fr", "capt", "col", "gen", "lt", "sgt"];

    private static readonly HashSet<string> Suffixes =
        ["jr", "sr", "ii", "iii", "iv", "v", "md", "phd", "dds", "dmd", "esq", "cpa", "rn", "pe", "mba", "jd", "do", "dvm"];

    /// <summary>Common English nicknames → formal first name. Lookups go both ways through <see cref="Canonical"/>.</summary>
    private static readonly Dictionary<string, string> Nicknames = BuildNicknames(
        ("alexander", "alex al xander sandy"), ("alexandra", "alex alexa sandra sandy lexi"),
        ("andrew", "andy drew"), ("anthony", "tony"), ("barbara", "barb barbie babs"),
        ("benjamin", "ben benny benji"), ("charles", "charlie chuck chas chaz"), ("christina", "chris tina christy"),
        ("christopher", "chris topher kit"), ("catherine", "cathy kate katie cat kathy katherine kathryn"),
        ("daniel", "dan danny"), ("david", "dave davey"), ("deborah", "deb debbie debra"),
        ("donald", "don donnie"), ("douglas", "doug"), ("edward", "ed eddie ted ned"),
        ("elizabeth", "liz lizzie beth betty eliza libby lisa betsy"), ("frederick", "fred freddie"),
        ("gerald", "gerry jerry"), ("gregory", "greg"), ("henry", "hank harry hal"),
        ("james", "jim jimmy jamie"), ("jeffrey", "jeff geoff geoffrey"), ("jennifer", "jen jenny jenn"),
        ("john", "jack johnny jon"), ("jonathan", "jon jonny nathan"), ("joseph", "joe joey"),
        ("joshua", "josh"), ("katherine", "kate katie kathy kat kay"), ("kenneth", "ken kenny"),
        ("lawrence", "larry laurence"), ("leonard", "leo len lenny"), ("margaret", "maggie meg peggy marge greta"),
        ("matthew", "matt matty"), ("michael", "mike mikey mick mickey"), ("nicholas", "nick nicky"),
        ("patricia", "pat patty trish tricia"), ("patrick", "pat paddy"), ("peter", "pete"),
        ("philip", "phil phillip"), ("raymond", "ray"), ("rebecca", "becky becca"),
        ("richard", "rick ricky dick rich richie"), ("robert", "rob bob bobby robbie bert"),
        ("ronald", "ron ronnie"), ("samuel", "sam sammy"), ("samantha", "sam sammy"),
        ("stephen", "steve steven stevie"), ("susan", "sue susie suzy suzanne"), ("theodore", "ted teddy theo"),
        ("thomas", "tom tommy"), ("timothy", "tim timmy"), ("victoria", "vicky tori vickie"),
        ("walter", "walt wally"), ("william", "will bill billy willy liam"), ("zachary", "zach zack"));

    private static Dictionary<string, string> BuildNicknames(params (string Formal, string Nicks)[] entries)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (formal, nicks) in entries)
        {
            map.TryAdd(formal, formal);
            // A nickname that belongs to several names (pat, sam, chris) keeps its first mapping; Similar() also
            // compares the raw names, so "sam" still matches both "samuel" and "samantha".
            foreach (var n in nicks.Split(' ')) map.TryAdd(n, formal);
        }
        return map;
    }

    /// <summary>Formal form of a first name if it's a known nickname, otherwise the name itself.</summary>
    public static string Canonical(string first) => Nicknames.TryGetValue(first, out var formal) ? formal : first;

    private static IEnumerable<string> Formals(string first)
    {
        yield return first;
        if (Nicknames.TryGetValue(first, out var f)) yield return f;
    }

    public static NameKey KeyOf(Contact c)
    {
        var first = Clean(c.GivenName);
        var last = Clean(c.Surname);
        if (first is null && last is null && Clean(c.DisplayName) is { } display)
        {
            // Display name only: "Bob Smith" → first "bob", last "smith". A single word is kept as the full name only.
            var parts = display.Split(' ');
            if (parts.Length >= 2 && !LooksLikeCompany(c))
            {
                first = parts[0];
                last = parts[^1];
            }
            else
            {
                return new NameKey(null, null, display);
            }
        }
        if (first is not null || last is not null)
            return new NameKey(first, last, string.Join(' ', new[] { first, last }.Where(s => s is not null)));
        // Company-only contacts ("Acme Plumbing") compare by company name.
        return new NameKey(null, null, Clean(c.Company));
    }

    /// <summary>A display name equal to the company name is a company contact, not a person.</summary>
    private static bool LooksLikeCompany(Contact c) =>
        c.Company is not null && string.Equals(Clean(c.DisplayName), Clean(c.Company), StringComparison.Ordinal);

    public static NameRelation Compare(NameKey a, NameKey b)
    {
        if (a.IsEmpty || b.IsEmpty) return NameRelation.Unknown;
        if (a.Full == b.Full) return NameRelation.Same;
        if (a.First is not null && b.First is not null && a.Last is not null && a.Last == b.Last)
        {
            if (a.First == b.First) return NameRelation.Same;
            if (FirstNamesEquivalent(a.First, b.First)) return NameRelation.Similar;
        }
        // Small spelling differences in the whole name ("Jon Smyth" / "John Smith").
        if (a.Full!.Length >= 6 && b.Full!.Length >= 6 && JaroWinkler(a.Full, b.Full) >= 0.93) return NameRelation.Similar;
        return NameRelation.Different;
    }

    private static bool FirstNamesEquivalent(string a, string b)
    {
        // An initial: "J" vs "John".
        if (a.Length == 1 || b.Length == 1) return a[0] == b[0];
        if (Formals(a).Intersect(Formals(b)).Any()) return true;
        // Both nicknames of the same formal name ("Bob" / "Rob").
        if (Canonical(a) == Canonical(b)) return true;
        return JaroWinkler(a, b) >= 0.92;
    }

    /// <summary>Lowercase, accents removed, punctuation dropped, titles and suffixes removed. Null if nothing is left.</summary>
    public static string? Clean(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var decomposed = s.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            var cat = CharUnicodeInfo.GetUnicodeCategory(ch);
            if (cat == UnicodeCategory.NonSpacingMark) continue;
            if (char.IsLetterOrDigit(ch)) sb.Append(char.ToLowerInvariant(ch));
            else if (ch is '\'' or '’') continue; // O'Brien → obrien
            else sb.Append(' ');
        }
        var words = sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
        while (words.Count > 1 && Titles.Contains(words[0])) words.RemoveAt(0);
        while (words.Count > 1 && Suffixes.Contains(words[^1])) words.RemoveAt(words.Count - 1);
        return words.Count == 0 ? null : string.Join(' ', words);
    }

    /// <summary>Jaro-Winkler similarity in [0, 1].</summary>
    public static double JaroWinkler(string a, string b)
    {
        if (a == b) return 1;
        if (a.Length == 0 || b.Length == 0) return 0;
        var window = Math.Max(0, Math.Max(a.Length, b.Length) / 2 - 1);
        var aMatched = new bool[a.Length];
        var bMatched = new bool[b.Length];
        var matches = 0;
        for (var i = 0; i < a.Length; i++)
        {
            var lo = Math.Max(0, i - window);
            var hi = Math.Min(b.Length - 1, i + window);
            for (var j = lo; j <= hi; j++)
            {
                if (bMatched[j] || a[i] != b[j]) continue;
                aMatched[i] = bMatched[j] = true;
                matches++;
                break;
            }
        }
        if (matches == 0) return 0;
        var transpositions = 0;
        for (int i = 0, j = 0; i < a.Length; i++)
        {
            if (!aMatched[i]) continue;
            while (!bMatched[j]) j++;
            if (a[i] != b[j]) transpositions++;
            j++;
        }
        double m = matches;
        var jaro = (m / a.Length + m / b.Length + (m - transpositions / 2.0) / m) / 3;
        var prefix = 0;
        while (prefix < Math.Min(4, Math.Min(a.Length, b.Length)) && a[prefix] == b[prefix]) prefix++;
        return jaro + prefix * 0.1 * (1 - jaro);
    }
}

public static class PhoneMatching
{
    /// <summary>
    /// Comparable form of a phone number: its last 10 digits (so "+1 (555) 010-1234", "555.010.1234" and
    /// "15550101234" agree), ignoring extensions. Null for numbers too short to identify anyone reliably.
    /// </summary>
    public static string? Key(string number)
    {
        var lower = number.ToLowerInvariant();
        foreach (var marker in new[] { "ext", "x", "#", ";", "," })
        {
            var i = lower.IndexOf(marker, StringComparison.Ordinal);
            if (i > 0) lower = lower[..i];
        }
        var digits = ContactNormalizer.DigitsOnly(lower);
        return digits.Length >= 10 ? digits[^10..] : null;
    }

    /// <summary>Exact-digits fallback for short numbers, so they still aren't copied twice during a merge.</summary>
    public static string LooseKey(string number) => Key(number) ?? ContactNormalizer.DigitsOnly(number);
}
