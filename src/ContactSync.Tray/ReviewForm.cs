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
        // Open tall enough to show a good stretch of the list; the window can be resized or maximized for more.
        var screen = Screen.FromPoint(Cursor.Position).WorkingArea;
        Size = new Size(Math.Min(1100, screen.Width * 9 / 10), Math.Max(600, screen.Height * 85 / 100));
        MinimumSize = new Size(560, 400);
        MaximizeBox = true;
        Padding = new Padding(12);

        var duplicates = result.Duplicates.Count;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5 };
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        layout.Controls.Add(new WrapLabel { Text = Headline(plan, kind), Font = new Font(Font.FontFamily, 11f, FontStyle.Bold) });
        layout.Controls.Add(new WrapLabel { Text = Explanation(plan, kind) });

        // Duplicates are best reviewed before the first sync: merging then adopts the existing Gmail contact
        // (keeping its photo and star) instead of adding a second copy of that person.
        var reviewDuplicates = new Button
        {
            Text = $"Review {duplicates} possible duplicate{(duplicates == 1 ? "" : "s")} first…",
            AutoSize = true,
            DialogResult = DialogResult.Retry,
        };
        var banner = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoSize = true,
            ColumnCount = 2,
            BackColor = Color.FromArgb(255, 244, 206),
            Padding = new Padding(8),
            Margin = new Padding(0, 8, 0, 8),
            Visible = duplicates > 0 && kind != ReviewKind.Held,
        };
        banner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        banner.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        // A plain label sized from the main layout: a WrapLabel would wrap to the banner's starting width,
        // which can be tiny, and push the list down to a couple of rows.
        var bannerText = new Label
        {
            AutoSize = true,
            Text = $"{duplicates} Gmail contact{(duplicates == 1 ? " looks" : "s look")} like the same people as Outlook contacts. " +
                   (kind == ReviewKind.FirstSync
                       ? "Review them first, or your phone will show those people twice."
                       : "Review them so your phone shows each person once."),
            ForeColor = Color.Black,
            Anchor = AnchorStyles.Left,
        };
        void FitBanner() => bannerText.MaximumSize =
            new Size(Math.Max(200, layout.ClientSize.Width - reviewDuplicates.PreferredSize.Width - banner.Padding.Horizontal - 40), 0);
        layout.Resize += (_, _) => FitBanner();
        FitBanner();
        banner.Controls.Add(bannerText, 0, 0);
        banner.Controls.Add(reviewDuplicates, 1, 0);
        layout.Controls.Add(banner);

        var list = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, GridLines = false };
        list.Columns.Add("Change", 130);
        list.Columns.Add("Name", 240);
        list.Columns.Add("Details", 420);
        list.BeginUpdate();
        // When Outlook changes too, say which side each Gmail change is on.
        var inGmail = plan.IsTwoWay || plan.Outlook.Count > 0 ? " in Gmail" : "";
        foreach (var op in plan.TwoWay)
            foreach (var c in op.Conflicts)
                list.Items.Add(Row("Conflict", op.Result,
                    $"{c.Field} changed on both sides: keeping {c.Winner}'s \"{c.Kept ?? "(empty)"}\" over \"{c.Dropped ?? "(empty)"}\""));
        foreach (var d in plan.Deletes)
            list.Items.Add(Row("Remove" + (inGmail.Length > 0 ? " from Gmail" : ""), d.Existing.Data, d.Reason switch
            {
                DeleteReason.RemovedFromOutlook => "No longer in Outlook",
                DeleteReason.MergedIntoOutlook => "Duplicate you merged; the Outlook contact already has its synced copy",
                _ => "Extra copy of the same contact",
            }));
        foreach (var u in plan.Updates)
            list.Items.Add(Row((u.Reason == UpdateReason.Adopted ? "Link" : "Update") + inGmail, u.Desired, u.Reason switch
            {
                UpdateReason.EditedInGmail => "Was edited on the phone or in Gmail; the Outlook version will be put back",
                UpdateReason.Adopted => "Already in Gmail; it becomes the synced copy (keeps its photo and star)",
                _ => plan.IsTwoWay ? "Changed in Outlook (or merged with changes from both sides)" : "Changed in Outlook",
            }));
        foreach (var c in plan.Creates)
            list.Items.Add(Row(inGmail.Length > 0 ? "Add to Gmail" : "Add", c.Desired, Describe(c.Desired)));
        foreach (var u in plan.GmailUnlinks)
            list.Items.Add(Row("Unlink" + inGmail, u.Data, "Left the sync scope; stays in Gmail, no longer synced"));

        var o = plan.Outlook;
        foreach (var d in o.Deletes)
            list.Items.Add(Row("Remove from Outlook", d.Existing, d.Reason == DeleteReason.RemovedFromGmail
                ? "No longer in Gmail (Outlook keeps it in Deleted Items)"
                : "Extra copy of the same contact"));
        foreach (var u in o.Updates)
            list.Items.Add(Row(u.Reason == UpdateReason.Adopted ? "Link in Outlook" : "Update in Outlook", u.Desired, u.Reason switch
            {
                UpdateReason.EditedInOutlook => "Was edited in Outlook; the Gmail version will be put back",
                _ when plan.IsTwoWay => "Changed in Gmail (or merged with changes from both sides)",
                UpdateReason.Adopted => "Already in Outlook; it becomes the synced copy",
                _ => "Changed in Gmail",
            }));
        foreach (var c in o.Creates)
            list.Items.Add(Row("Add to Outlook", c.Desired, Describe(c.Desired)));
        foreach (var u in o.Unlinks)
            list.Items.Add(Row("Unlink in Outlook", u, "Left the sync scope; stays in Outlook, no longer synced"));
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
        var o = plan.Outlook;
        var gmailCounts = $"{plan.Creates.Count} to add, {plan.Updates.Count} to update, {plan.Deletes.Count} to remove";
        var outlookCounts = $"{o.Creates.Count} to add, {o.Updates.Count} to update, {o.Deletes.Count} to remove";
        var counts = (plan.Creates.Count + plan.Updates.Count + plan.Deletes.Count > 0, o.Count > 0) switch
        {
            (true, true) => $"Gmail: {gmailCounts}. Outlook: {outlookCounts}",
            (false, true) => $"Outlook: {outlookCounts}",
            _ => gmailCounts,
        };
        var heldDeletes = o.Deletes.Count > 0
            ? $"{o.Deletes.Count} contacts from Outlook"
            : $"{plan.Deletes.Count} contacts from Gmail";
        return kind switch
        {
            ReviewKind.FirstSync => $"First sync: {counts}",
            ReviewKind.Held => $"ContactSync stopped before removing {heldDeletes}",
            _ => plan.HasChanges ? $"Next sync: {counts}" : "Everything is already in sync",
        };
    }

    private static string Explanation(SyncPlan plan, ReviewKind kind)
    {
        var untouched = (plan.GmailOnlyCount == 0 ? "" : $" {plan.GmailOnlyCount} contacts that are only in Gmail won't be changed.")
                        + (plan.OutlookOnlyCount == 0 ? "" : $" {plan.OutlookOnlyCount} contacts that are only in Outlook won't be changed.")
                        + (plan.AwaitingReview == 0 ? "" : $" {plan.AwaitingReview} new contacts look like someone on the other side and aren't copied until you review the possible duplicates.")
                        + (plan.ConflictCount == 0 ? "" : $" {plan.ConflictCount} details were changed differently on both sides; the Conflict rows show which version is kept.");
        return kind switch
        {
            ReviewKind.FirstSync =>
                "Nothing has been copied yet. Check that this looks right, then approve. A backup of the contacts being changed is saved first." +
                untouched,
            ReviewKind.Held =>
                $"{plan.HoldReason} This can happen when many contacts are deleted or moved at once, or when Outlook or Gmail returns an incomplete list. " +
                "If the removals are expected, allow them once (a backup is saved first). Otherwise choose Not now; ContactSync keeps checking and continues on its own once things look normal again.",
            _ => "Changes are copied on the regular schedule." + untouched,
        };
    }
}
