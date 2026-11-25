using System.Text;
using ContactSync.Core.Model;

namespace ContactSync.Core.Infrastructure;

/// <summary>
/// Writes vCard 3.0, so a backup can be restored by hand through contacts.google.com → Import.
/// The JSON backup is the complete record; the .vcf is the convenient one.
/// </summary>
public static class VCardWriter
{
    public static string Write(IEnumerable<Contact> contacts)
    {
        var sb = new StringBuilder();
        foreach (var c in contacts) AppendCard(sb, c);
        return sb.ToString();
    }

    private static void AppendCard(StringBuilder sb, Contact c)
    {
        sb.Append("BEGIN:VCARD\r\nVERSION:3.0\r\n");
        Line(sb, "FN", Esc(c.BestName));
        Line(sb, "N", string.Join(';', new[] { c.Surname, c.GivenName, c.MiddleName, c.Prefix, c.Suffix }.Select(Esc)));
        if (c.Nickname is not null) Line(sb, "NICKNAME", Esc(c.Nickname));
        if (c.Company is not null || c.Department is not null) Line(sb, "ORG", $"{Esc(c.Company)};{Esc(c.Department)}");
        if (c.JobTitle is not null) Line(sb, "TITLE", Esc(c.JobTitle));
        foreach (var e in c.Emails) Line(sb, "EMAIL;TYPE=INTERNET", Esc(e.Address));
        foreach (var p in c.Phones) Line(sb, $"TEL;TYPE={PhoneType(p.Kind)}", Esc(p.Number));
        foreach (var a in c.Addresses)
            Line(sb, $"ADR;TYPE={a.Kind.ToString().ToUpperInvariant()}",
                $";;{Esc(a.Street)};{Esc(a.City)};{Esc(a.Region)};{Esc(a.PostalCode)};{Esc(a.Country)}");
        foreach (var w in c.Websites) Line(sb, "URL", Esc(w));
        if (c.Birthday is { } b)
            Line(sb, "BDAY", b.Year is { } y ? $"{y:D4}-{b.Month:D2}-{b.Day:D2}" : $"--{b.Month:D2}-{b.Day:D2}");
        if (c.Notes is not null) Line(sb, "NOTE", Esc(c.Notes));
        if (c.Labels.Count > 0) Line(sb, "CATEGORIES", string.Join(',', c.Labels.Select(Esc)));
        sb.Append("END:VCARD\r\n");
    }

    private static string PhoneType(PhoneKind k) => k switch
    {
        PhoneKind.Mobile => "CELL",
        PhoneKind.Work => "WORK,VOICE",
        PhoneKind.Home => "HOME,VOICE",
        PhoneKind.WorkFax => "WORK,FAX",
        PhoneKind.HomeFax => "HOME,FAX",
        PhoneKind.Pager => "PAGER",
        PhoneKind.Main => "PREF,VOICE",
        _ => "VOICE",
    };

    private static void Line(StringBuilder sb, string name, string value) => sb.Append(name).Append(':').Append(value).Append("\r\n");

    internal static string Esc(string? s) => s is null
        ? ""
        : s.Replace("\\", "\\\\").Replace(";", "\\;").Replace(",", "\\,").Replace("\r\n", "\\n").Replace("\n", "\\n");
}
