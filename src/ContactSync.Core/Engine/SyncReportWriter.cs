using System.Text;
using ContactSync.Core.Model;
using ContactSync.Core.Planning;

namespace ContactSync.Core.Engine;

/// <summary>Human-readable plan report (opens in Excel). Used to approve the first sync and to explain held runs.</summary>
public static class SyncReportWriter
{
    public static void WriteCsv(SyncPlan plan, string path)
    {
        var sb = new StringBuilder();
        sb.AppendLine("Action,Reason,Name,Company,Emails,Phones,Labels");
        foreach (var c in plan.Creates) Row(sb, "Create", "New in Outlook", c.Desired);
        foreach (var u in plan.Updates)
            Row(sb, u.Reason == UpdateReason.Adopted ? "Link" : "Update", u.Reason switch
            {
                UpdateReason.EditedInGmail => "Edited in Gmail; Outlook wins",
                UpdateReason.Adopted => "Existing Gmail contact merged by you; becomes the synced copy",
                _ => "Changed in Outlook",
            }, u.Desired);
        foreach (var d in plan.Deletes)
            Row(sb, "Delete", d.Reason switch
            {
                DeleteReason.RemovedFromOutlook => "Removed from Outlook",
                DeleteReason.MergedIntoOutlook => "Gmail duplicate you merged with its Outlook contact",
                _ => "Duplicate synced copy",
            }, d.Existing.Data);
        foreach (var u in plan.GmailUnlinks) Row(sb, "Unlink", "Left the sync scope; stays in Gmail, no longer synced", u.Data);

        var o = plan.Outlook;
        foreach (var c in o.Creates) Row(sb, "Create in Outlook", "New in Gmail", c.Desired);
        foreach (var u in o.Updates)
            Row(sb, u.Reason == UpdateReason.Adopted ? "Link in Outlook" : "Update in Outlook", u.Reason switch
            {
                UpdateReason.EditedInOutlook => "Edited in Outlook; Gmail wins",
                UpdateReason.Adopted => "Existing Outlook contact merged by you; becomes the synced copy",
                _ => "Changed in Gmail",
            }, u.Desired);
        foreach (var d in o.Deletes)
            Row(sb, "Delete from Outlook", d.Reason == DeleteReason.RemovedFromGmail ? "Removed from Gmail" : "Duplicate synced copy", d.Existing);
        foreach (var u in o.Unlinks) Row(sb, "Unlink in Outlook", "Left the sync scope; stays in Outlook, no longer synced", u);
        sb.AppendLine();
        sb.AppendLine($"# Summary,{Csv(plan.Summary)}");
        if (plan.HoldReason is not null) sb.AppendLine($"# HELD,{Csv(plan.HoldReason)}");
        foreach (var w in plan.Warnings) sb.AppendLine($"# Warning,{Csv(w)}");
        // UTF-8 with BOM so Excel on Windows reads accented names correctly.
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
    }

    private static void Row(StringBuilder sb, string action, string reason, Contact c) =>
        sb.AppendLine(string.Join(',',
            Csv(action), Csv(reason), Csv(c.BestName), Csv(c.Company),
            Csv(string.Join("; ", c.Emails.Select(e => e.Address))),
            Csv(string.Join("; ", c.Phones.Select(p => $"{p.Kind} {p.Number}"))),
            Csv(string.Join("; ", c.Labels))));

    internal static string Csv(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        // Neutralize spreadsheet formula injection from contact data.
        if (s[0] is '=' or '+' or '-' or '@') s = "'" + s;
        return s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? $"\"{s.Replace("\"", "\"\"")}\"" : s;
    }
}
