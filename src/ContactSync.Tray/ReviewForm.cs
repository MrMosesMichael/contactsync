using ContactSync.Core.Engine;
using ContactSync.Core.Model;
using ContactSync.Core.Planning;

namespace ContactSync.Tray;

internal enum ReviewKind
{
    /// <summary>Nothing has been written yet; approving starts syncing.</summary>
    FirstSync,
    /// <summary>A safety gate stopped the sync; approving allows these deletions once.</summary>
    Held,
    /// <summary>Just looking; sync is already running normally.</summary>
    Preview,
}

/// <summary>Shows what a sync would do and asks for approval when one is needed. DialogResult.OK = approved.</summary>
internal sealed class ReviewForm : Form
{
    public ReviewForm(SyncResult result, ReviewKind kind)
    {
        var plan = result.Plan;
        Text = kind switch
        {
            ReviewKind.FirstSync => "ContactSync – Review the first sync",
            ReviewKind.Held => "ContactSync – Sync paused for safety",
            _ => "ContactSync – Pending changes",
        };
        Icon = TrayIcons.App;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(820, 600);
        MinimumSize = new Size(560, 400);
        Padding = new Padding(12);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        layout.Controls.Add(new WrapLabel { Text = Headline(plan, kind), Font = new Font(Font.FontFamily, 11f, FontStyle.Bold) });
        layout.Controls.Add(new WrapLabel { Text = Explanation(plan, kind) });

        var list = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, GridLines = false };
        list.Columns.Add("Change", 90);
        list.Columns.Add("Name", 240);
        list.Columns.Add("Details", 420);
        list.BeginUpdate();
        foreach (var d in plan.Deletes)
            list.Items.Add(Row("Remove", d.Existing.Data, d.Reason == DeleteReason.RemovedFromOutlook ? "No longer in Outlook" : "Extra copy of the same contact"));
        foreach (var u in plan.Updates)
            list.Items.Add(Row("Update", u.Desired, u.Reason == UpdateReason.EditedInGmail
                ? "Was edited on the phone or in Gmail; the Outlook version will be put back"
                : "Changed in Outlook"));
        foreach (var c in plan.Creates)
            list.Items.Add(Row("Add", c.Desired, Describe(c.Desired)));
        list.EndUpdate();
        layout.Controls.Add(list);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Margin = new Padding(0, 8, 0, 0) };
        var close = new Button { Text = kind == ReviewKind.Preview ? "Close" : "Not now", AutoSize = true, DialogResult = DialogResult.Cancel };
        buttons.Controls.Add(close);
        CancelButton = close;
        if (kind != ReviewKind.Preview)
        {
            var approve = new Button
            {
                Text = kind == ReviewKind.FirstSync ? "Approve and start syncing" : $"Allow these {plan.Deletes.Count} removals once",
                AutoSize = true,
                DialogResult = DialogResult.OK,
            };
            buttons.Controls.Add(approve);
        }
        if (result.ReportPath is { } report)
        {
            var open = new Button { Text = "Open full report (Excel)", AutoSize = true };
            open.Click += (_, _) => Dialogs.Open(report);
            buttons.Controls.Add(open);
        }
        layout.Controls.Add(buttons);

        Controls.Add(layout);
    }

    private static ListViewItem Row(string change, Contact contact, string details) =>
        new([change, ContactName(contact), details]);

    private static string ContactName(Contact c) => string.IsNullOrWhiteSpace(c.BestName) ? "(no name)" : c.BestName;

    private static string Describe(Contact c)
    {
        var parts = new List<string>();
        if (c.Emails.Count > 0) parts.Add(c.Emails[0].Address);
        if (c.Phones.Count > 0) parts.Add(c.Phones[0].Number);
        if (c.Labels.Count > 0) parts.Add("Labels: " + string.Join(", ", c.Labels));
        return string.Join("  ·  ", parts);
    }

    private static string Headline(SyncPlan plan, ReviewKind kind)
    {
        var counts = $"{plan.Creates.Count} to add, {plan.Updates.Count} to update, {plan.Deletes.Count} to remove";
        return kind switch
        {
            ReviewKind.FirstSync => $"First sync: {counts}",
            ReviewKind.Held => $"ContactSync stopped before removing {plan.Deletes.Count} contacts from Gmail",
            _ => plan.HasChanges ? $"Next sync: {counts}" : "Everything is already in sync",
        };
    }

    private static string Explanation(SyncPlan plan, ReviewKind kind)
    {
        var untouched = plan.GmailOnlyCount == 0 ? ""
            : $" {plan.GmailOnlyCount} contacts that are only in Gmail won't be changed.";
        return kind switch
        {
            ReviewKind.FirstSync =>
                "Nothing has been copied yet. Check that this looks right, then approve. A backup of the Gmail contacts is saved first." +
                untouched +
                (plan.GmailOnlyCount > 0
                    ? " If some of those are the same people as Outlook contacts, the phone shows both until duplicates are reviewed."
                    : ""),
            ReviewKind.Held =>
                $"{plan.HoldReason} This can happen when contacts are deleted or moved in Outlook, or when Outlook returns an incomplete list. " +
                "If the removals are expected, allow them once (a backup is saved first). Otherwise choose Not now; ContactSync keeps checking and continues on its own once Outlook looks normal again.",
            _ => "Changes are copied from Outlook to Gmail on the regular schedule." + untouched,
        };
    }
}
