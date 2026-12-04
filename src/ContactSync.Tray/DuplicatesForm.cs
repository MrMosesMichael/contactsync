using ContactSync.Core.Infrastructure;
using ContactSync.Core.Matching;
using ContactSync.Core.Model;

namespace ContactSync.Tray;

/// <summary>
/// Side-by-side review of contacts that look like the same person in Outlook and Gmail. The user merges each pair
/// (keeping Outlook's details, Gmail's, or both), marks it Not the same person, or leaves it for later;
/// <see cref="Choices"/> holds the decisions when DialogResult is OK.
/// </summary>
internal sealed class DuplicatesForm : Form
{
    private readonly IReadOnlyList<DuplicateCandidate> _candidates;
    private readonly Dictionary<DuplicateCandidate, MatchDecisionKind?> _decisions = [];
    private readonly ListView _list;
    private readonly TextBox _outlookBox;
    private readonly TextBox _gmailBox;
    private readonly Label _outcome;
    private readonly Button _save;
    private readonly Button _keepOutlook;
    private readonly Button _keepGmail;
    private readonly Button _combine;
    private readonly Button _notSame;
    private readonly SyncSettings _sync;
    private readonly MatchDecisionKind _default;
    private readonly Button _undecided;

    public IReadOnlyList<ReviewChoice> Choices =>
        _decisions.Where(d => d.Value is not null).Select(d => new ReviewChoice(d.Key, d.Value!.Value)).ToList();

    public DuplicatesForm(IReadOnlyList<DuplicateCandidate> candidates, SyncSettings sync)
    {
        _candidates = candidates;
        _sync = sync;
        _default = ContactMerge.DefaultKind(sync);
        foreach (var c in candidates) _decisions[c] = null;

        Text = "ContactSync – Possible duplicates";
        Icon = TrayIcons.App;
        StartPosition = FormStartPosition.CenterScreen;
        Size = new Size(980, 720);
        MinimumSize = new Size(700, 520);
        Padding = new Padding(12);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 6 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));     // headline
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));     // explanation
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 50));  // list
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));     // decision buttons
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 50));  // comparison
        layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));     // footer

        var likely = candidates.Count(c => c.Strength == MatchStrength.Likely);
        layout.Controls.Add(new WrapLabel
        {
            Text = $"{candidates.Count} Gmail {Plural(candidates.Count, "contact looks", "contacts look")} like {Plural(candidates.Count, "an Outlook contact", "Outlook contacts")}",
            Font = new Font(Font.FontFamily, 11f, FontStyle.Bold),
        });
        layout.Controls.Add(new WrapLabel
        {
            Text = "If they're the same person, merge them so the phone shows that person once. Choose whose details to keep: " +
                   "Outlook's, Gmail's, or both combined. Details that aren't kept stay in the backup. " +
                   $"With your sync settings, {Label(_default)} is the usual choice. " +
                   "If they're different people, choose Not the same person and ContactSync won't ask again. Anything you leave undecided stays as it is.",
            Margin = new Padding(0, 4, 0, 8),
        });

        _list = new ListView
        {
            Dock = DockStyle.Fill,
            View = View.Details,
            FullRowSelect = true,
            HideSelection = false,
            MultiSelect = true,
            ShowGroups = true,
        };
        _list.Columns.Add("Decision", 120);
        _list.Columns.Add("Outlook contact", 200);
        _list.Columns.Add("Gmail contact", 200);
        _list.Columns.Add("Why they look alike", 400);
        var likelyGroup = new ListViewGroup("likely", $"Likely the same person ({likely})");
        var possibleGroup = new ListViewGroup("possible", $"Possibly the same person – please check ({candidates.Count - likely})");
        _list.Groups.AddRange([likelyGroup, possibleGroup]);
        _list.BeginUpdate();
        foreach (var c in candidates)
        {
            var item = new ListViewItem(["", c.Outlook.BestName, c.Gmail.Data.BestName, string.Join(" · ", c.Reasons)])
            {
                Tag = c,
                Group = c.Strength == MatchStrength.Likely ? likelyGroup : possibleGroup,
            };
            _list.Items.Add(item);
        }
        _list.EndUpdate();
        _list.SelectedIndexChanged += (_, _) => ShowSelection();
        _list.KeyDown += OnListKeyDown;
        layout.Controls.Add(_list);

        var decide = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, Margin = new Padding(0, 6, 0, 6) };
        _keepOutlook = new Button { Text = "Keep &Outlook's", AutoSize = true };
        _keepGmail = new Button { Text = "Keep &Gmail's", AutoSize = true };
        _combine = new Button { Text = "&Combine both", AutoSize = true };
        foreach (var (button, kind) in new[] { (_keepOutlook, MatchDecisionKind.KeepOutlook), (_keepGmail, MatchDecisionKind.KeepGmail), (_combine, MatchDecisionKind.Combine) })
        {
            if (kind == _default) button.Font = new Font(button.Font, FontStyle.Bold);
            button.Click += (_, _) => Decide(kind);
        }
        _notSame = new Button { Text = "&Not the same person", AutoSize = true, Margin = new Padding(16, 3, 3, 3) };
        _undecided = new Button { Text = "&Decide later", AutoSize = true };
        var mergeAllLikely = new Button { Text = $"{Label(_default)} for all {likely} likely matches", AutoSize = true, Enabled = likely > 0, Margin = new Padding(24, 3, 3, 3) };
        _notSame.Click += (_, _) => Decide(MatchDecisionKind.NotDuplicate);
        _undecided.Click += (_, _) => Decide(null);
        mergeAllLikely.Click += (_, _) =>
        {
            foreach (ListViewItem item in _list.Items)
                if (item.Tag is DuplicateCandidate { Strength: MatchStrength.Likely } c && _decisions[c] is null) Set(item, _default);
            UpdateFooter();
            ShowSelection();
        };
        decide.Controls.AddRange([_keepOutlook, _keepGmail, _combine, _notSame, _undecided, mergeAllLikely]);
        layout.Controls.Add(decide);

        var compare = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 3, Margin = new Padding(0) };
        compare.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        compare.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 50));
        compare.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        compare.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        compare.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        compare.Controls.Add(new Label { Text = "In Outlook", AutoSize = true, Font = new Font(Font, FontStyle.Bold) }, 0, 0);
        compare.Controls.Add(new Label { Text = "In Gmail", AutoSize = true, Font = new Font(Font, FontStyle.Bold) }, 1, 0);
        _outlookBox = DetailBox();
        _gmailBox = DetailBox();
        compare.Controls.Add(_outlookBox, 0, 1);
        compare.Controls.Add(_gmailBox, 1, 1);
        _outcome = new WrapLabel { Margin = new Padding(0, 6, 0, 0) };
        compare.Controls.Add(_outcome, 0, 2);
        compare.SetColumnSpan(_outcome, 2);
        layout.Controls.Add(compare);

        var footer = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Margin = new Padding(0, 8, 0, 0) };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        _save = new Button { AutoSize = true, DialogResult = DialogResult.OK };
        footer.Controls.AddRange([cancel, _save]);
        CancelButton = cancel;
        layout.Controls.Add(footer);

        Controls.Add(layout);
        UpdateFooter();
        if (_list.Items.Count > 0) _list.Items[0].Selected = true;
        ShowSelection();
    }

    private static TextBox DetailBox() => new()
    {
        Dock = DockStyle.Fill,
        Multiline = true,
        ReadOnly = true,
        ScrollBars = ScrollBars.Vertical,
        BackColor = SystemColors.Window,
        Margin = new Padding(0, 2, 6, 0),
    };

    private void OnListKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Control && e.KeyCode == Keys.A)
        {
            foreach (ListViewItem item in _list.Items) item.Selected = true;
            e.Handled = true;
        }
    }

    private void Decide(MatchDecisionKind? kind)
    {
        var selected = _list.SelectedItems.Cast<ListViewItem>().ToList();
        if (selected.Count == 0) return;
        foreach (var item in selected) Set(item, kind);
        UpdateFooter();

        // Move on to the next undecided pair, so a long list can be worked through with the keyboard.
        if (selected.Count == 1)
        {
            var next = _list.Items.Cast<ListViewItem>()
                .Skip(selected[0].Index + 1)
                .FirstOrDefault(i => _decisions[(DuplicateCandidate)i.Tag!] is null);
            if (next is not null)
            {
                _list.SelectedItems.Clear();
                next.Selected = next.Focused = true;
                next.EnsureVisible();
            }
        }
        ShowSelection();
        _list.Focus();
    }

    private void Set(ListViewItem item, MatchDecisionKind? kind)
    {
        var c = (DuplicateCandidate)item.Tag!;
        _decisions[c] = kind;
        item.Text = kind switch
        {
            null => "",
            MatchDecisionKind.NotDuplicate => "✖ Not the same",
            _ => "✔ " + Label(kind.Value),
        };
        item.ForeColor = kind == MatchDecisionKind.NotDuplicate ? SystemColors.GrayText : SystemColors.WindowText;
    }

    private void UpdateFooter()
    {
        var decided = _decisions.Values.Count(v => v is not null);
        _save.Text = decided == 0 ? "Save" : $"Save {decided} {Plural(decided, "decision", "decisions")}";
        _save.Enabled = decided > 0;
    }

    private void ShowSelection()
    {
        var selected = _list.SelectedItems.Cast<ListViewItem>().Select(i => (DuplicateCandidate)i.Tag!).ToList();
        _keepOutlook.Enabled = _keepGmail.Enabled = _combine.Enabled = _notSame.Enabled = _undecided.Enabled = selected.Count > 0;
        if (selected.Count != 1)
        {
            _outlookBox.Text = _gmailBox.Text = "";
            _outcome.Text = selected.Count > 1 ? $"{selected.Count} pairs selected." : "Select a pair to compare them.";
            return;
        }

        var c = selected[0];
        _outlookBox.Text = Describe(c.Outlook, labels: false);
        _gmailBox.Text = Describe(c.Gmail.Data, labels: true);

        var onlyGmail = ContactAdditions.Compute(c.Outlook, c.Gmail.Data).Describe();
        var onlyOutlook = ContactAdditions.Compute(c.Gmail.Data, c.Outlook).Describe();
        var combined = ContactMerge.Combine(c.Outlook, c.Gmail.Data);
        var lines = new List<string>
        {
            c.AlreadyInGmail
                ? "This person is already synced to Gmail, so merging removes this extra Gmail copy (it's saved in the backup and in Google's Trash for 30 days)."
                : "Merging makes these the synced copies of each other. The Gmail contact keeps its photo, star and labels.",
            "Keep Outlook's: " + (onlyGmail.Count == 0 ? "nothing is lost." : "drops what only Gmail has:  " + string.Join("  ·  ", onlyGmail)),
            "Keep Gmail's: " + (onlyOutlook.Count == 0 ? "nothing is lost." : "drops what only Outlook has:  " + string.Join("  ·  ", onlyOutlook)),
            "Combine both: " + (OutlookShape.Overflow(combined) is { Count: > 0 } overflow
                ? "keeps everything, but Outlook has no room for:  " + string.Join("  ·  ", overflow)
                : "keeps everything from both."),
        };
        _outcome.Text = string.Join("\n", lines);
    }

    private static string Label(MatchDecisionKind kind) => kind switch
    {
        MatchDecisionKind.KeepOutlook => "Keep Outlook's",
        MatchDecisionKind.KeepGmail => "Keep Gmail's",
        MatchDecisionKind.Combine => "Combine both",
        _ => "Merge",
    };

    private static string Describe(Contact c, bool labels)
    {
        var lines = new List<string> { c.BestName };
        var org = string.Join(", ", new[] { c.JobTitle, c.Company }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (org.Length > 0) lines.Add(org);
        lines.Add("");
        lines.AddRange(c.Phones.Select(p => $"Phone ({ContactAdditions.Describe(p.Kind)}): {p.Number}"));
        lines.AddRange(c.Emails.Select(e => $"Email: {e.Address}"));
        lines.AddRange(c.Addresses.Select(a => $"Address ({a.Kind.ToString().ToLowerInvariant()}): {ContactAdditions.Format(a)}"));
        lines.AddRange(c.Websites.Select(w => $"Website: {w}"));
        if (c.Birthday is { } b) lines.Add($"Birthday: {ContactAdditions.Format(b)}");
        if (labels && c.Categories.Count > 0) lines.Add($"Labels: {string.Join(", ", c.Categories)}");
        if (c.Notes is { } n) lines.AddRange(["", "Notes:", n]);
        return string.Join("\n", lines).ReplaceLineEndings("\r\n");
    }

    private static string Plural(int n, string one, string many) => n == 1 ? one : many;
}
