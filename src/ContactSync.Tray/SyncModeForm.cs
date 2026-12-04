using ContactSync.Core.Infrastructure;

namespace ContactSync.Tray;

/// <summary>
/// Chooses how to sync: the direction, the two-way conflict rule, and which contacts on each side take part.
/// <see cref="Result"/> holds the new settings when DialogResult is OK. Nothing is saved here.
/// </summary>
internal sealed class SyncModeForm : Form
{
    private readonly RadioButton _outlookToGmail = Radio("&Outlook → Gmail", "Outlook is the master copy. Gmail gets a copy of the Outlook contacts; edits made in Gmail to those copies are put back.");
    private readonly RadioButton _gmailToOutlook = Radio("&Gmail → Outlook", "Gmail is the master copy. Outlook gets a copy of the Gmail contacts; edits made in Outlook to those copies are put back.");
    private readonly RadioButton _twoWay = Radio("&Both ways", "Changes on either side are copied to the other, for people who edit contacts on their phone as well as in Outlook.");

    private readonly RadioButton _preferOutlook = Radio("Outlook's version wins", null);
    private readonly RadioButton _preferGmail = Radio("Gmail's version wins", null);
    private readonly RadioButton _newestWins = Radio("The most recent edit wins", "Outlook and Gmail only record when a contact was last edited, not each detail, so the contact edited last wins every conflicting detail.");

    private readonly RadioButton _allOutlook = Radio("All Outlook contacts", null);
    private readonly RadioButton _someOutlook = Radio("Only contacts in these folders or with these categories:", null);
    private readonly CheckedListBox _outlookChoices = new() { CheckOnClick = true, Height = 130, Dock = DockStyle.Fill, IntegralHeight = false };

    private readonly RadioButton _allGmail = Radio("All Gmail contacts", null);
    private readonly RadioButton _someGmail = Radio("Only Gmail contacts with this label:", null);
    private readonly ComboBox _gmailLabel = new() { Width = 260, DropDownStyle = ComboBoxStyle.DropDown };

    private readonly GroupBox _conflictsBox;
    private readonly GroupBox _outlookBox;
    private readonly GroupBox _gmailBox;
    private readonly Label _note = new WrapLabel { ForeColor = SystemColors.GrayText, Margin = new Padding(3, 8, 3, 3) };

    private const string DefaultFolder = "(default Contacts folder)";
    private const string FolderPrefix = "Folder: ";
    private const string CategoryPrefix = "Category: ";

    public SyncSettings? Result { get; private set; }

    /// <param name="folders">Outlook folder paths ("" for the default folder), if they could be read.</param>
    /// <param name="categories">Outlook categories in use.</param>
    /// <param name="labels">Gmail labels in use.</param>
    public SyncModeForm(SyncSettings current, IReadOnlyCollection<string> folders, IReadOnlyCollection<string> categories, IReadOnlyCollection<string> labels)
    {
        Text = "ContactSync – How to sync";
        Icon = TrayIcons.App;
        StartPosition = FormStartPosition.CenterParent;
        Size = new Size(640, 780);
        MinimumSize = new Size(560, 600);
        Padding = new Padding(12);

        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, AutoScroll = true };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));

        layout.Controls.Add(Box("Which way contacts are copied", _outlookToGmail, Hint(_outlookToGmail), _gmailToOutlook, Hint(_gmailToOutlook), _twoWay, Hint(_twoWay)));
        _conflictsBox = Box("When the same detail was changed on both sides (both ways only)",
            _preferOutlook, _preferGmail, _newestWins, Hint(_newestWins));
        layout.Controls.Add(_conflictsBox);

        // Outlook scope: folders, then categories; the saved choices are always listed even if Outlook couldn't be read.
        var folderItems = folders.Concat(current.OutlookScope.Folders).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(f => f.Length == 0 ? "" : f, StringComparer.OrdinalIgnoreCase)
            .Select(f => FolderPrefix + (f.Length == 0 ? DefaultFolder : f));
        var categoryItems = categories.Concat(current.OutlookScope.Categories).Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase).Select(c => CategoryPrefix + c);
        foreach (var item in folderItems.Concat(categoryItems))
        {
            var chosen = item.StartsWith(FolderPrefix, StringComparison.Ordinal)
                ? current.OutlookScope.Folders.Contains(FolderValue(item), StringComparer.OrdinalIgnoreCase)
                : current.OutlookScope.Categories.Contains(item[CategoryPrefix.Length..], StringComparer.OrdinalIgnoreCase);
            _outlookChoices.Items.Add(item, chosen);
        }
        _outlookBox = Box("Which Outlook contacts are copied to Gmail", _allOutlook, _someOutlook, _outlookChoices,
            new WrapLabel { Text = "A folder includes its subfolders. A contact is copied if it's in a ticked folder or has a ticked category.", ForeColor = SystemColors.GrayText });
        layout.Controls.Add(_outlookBox);

        _gmailLabel.Items.AddRange(labels.Concat(current.GmailScope.Label is { Length: > 0 } l ? [l] : [])
            .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).Cast<object>().ToArray());
        _gmailLabel.Text = current.GmailScope.Label ?? "";
        _gmailBox = Box("Which Gmail contacts are copied to Outlook", _allGmail, _someGmail, _gmailLabel,
            new WrapLabel { Text = "Type a new label name to create a label just for syncing, then add it to contacts in Gmail or on the phone.", ForeColor = SystemColors.GrayText });
        layout.Controls.Add(_gmailBox);
        layout.Controls.Add(_note);

        var footer = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoSize = true, FlowDirection = FlowDirection.RightToLeft, Margin = new Padding(0, 8, 0, 0) };
        var cancel = new Button { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        var ok = new Button { Text = "Save", AutoSize = true };
        ok.Click += (_, _) => Save();
        footer.Controls.AddRange([cancel, ok]);
        layout.Controls.Add(footer);
        AcceptButton = ok;
        CancelButton = cancel;
        Controls.Add(layout);

        // Radio buttons in different boxes are independent groups; within a box, WinForms groups them.
        (current.Direction switch { SyncDirection.GmailToOutlook => _gmailToOutlook, SyncDirection.TwoWay => _twoWay, _ => _outlookToGmail }).Checked = true;
        (current.Conflicts switch { ConflictRule.PreferGmail => _preferGmail, ConflictRule.NewestWins => _newestWins, _ => _preferOutlook }).Checked = true;
        (current.OutlookScope.Mode == ScopeMode.All ? _allOutlook : _someOutlook).Checked = true;
        (current.GmailScope.Mode == ScopeMode.All ? _allGmail : _someGmail).Checked = true;

        foreach (var r in new[] { _outlookToGmail, _gmailToOutlook, _twoWay, _allOutlook, _someOutlook, _allGmail, _someGmail })
            r.CheckedChanged += (_, _) => UpdateEnabled();
        _gmailLabel.TextChanged += (_, _) => { if (_gmailLabel.Focused) _someGmail.Checked = true; };
        _outlookChoices.ItemCheck += (_, _) => _someOutlook.Checked = true;
        UpdateEnabled();
    }

    private static string FolderValue(string item)
    {
        var f = item[FolderPrefix.Length..];
        return f == DefaultFolder ? "" : f;
    }

    private SyncDirection Direction => _gmailToOutlook.Checked ? SyncDirection.GmailToOutlook : _twoWay.Checked ? SyncDirection.TwoWay : SyncDirection.OutlookToGmail;

    private void UpdateEnabled()
    {
        var d = Direction;
        _conflictsBox.Enabled = d == SyncDirection.TwoWay;
        _outlookBox.Enabled = d != SyncDirection.GmailToOutlook;
        _gmailBox.Enabled = d != SyncDirection.OutlookToGmail;
        _outlookChoices.Enabled = _someOutlook.Checked;
        _gmailLabel.Enabled = _someGmail.Checked;
        _note.Text = d switch
        {
            SyncDirection.GmailToOutlook =>
                "ContactSync will create, change and delete contacts in Outlook to match Gmail. Outlook contacts that aren't from Gmail are never changed. " +
                "Deleted Outlook contacts go to Deleted Items, and Outlook is backed up first.",
            SyncDirection.TwoWay =>
                "ContactSync will create, change and delete contacts on both sides. Contacts that look like someone on the other side wait until you've reviewed " +
                "the possible duplicates, so nobody ends up twice. Both sides are backed up first.",
            _ => "ContactSync never changes Outlook in this mode.",
        } + " After saving, you'll see a preview of the first sync with these settings and approve it before anything changes.";
    }

    private void Save()
    {
        var outlookFolders = new List<string>();
        var outlookCategories = new List<string>();
        foreach (string item in _outlookChoices.CheckedItems)
        {
            if (item.StartsWith(FolderPrefix, StringComparison.Ordinal)) outlookFolders.Add(FolderValue(item));
            else outlookCategories.Add(item[CategoryPrefix.Length..]);
        }
        var label = _gmailLabel.Text.Trim();
        var d = Direction;

        if (d != SyncDirection.GmailToOutlook && _someOutlook.Checked && outlookFolders.Count + outlookCategories.Count == 0)
        {
            Dialogs.Info(this, "Tick at least one Outlook folder or category, or choose All Outlook contacts.");
            return;
        }
        if (d != SyncDirection.OutlookToGmail && _someGmail.Checked && label.Length == 0)
        {
            Dialogs.Info(this, "Choose or type the Gmail label, or choose All Gmail contacts.");
            return;
        }

        Result = new SyncSettings
        {
            Direction = d,
            Conflicts = _preferGmail.Checked ? ConflictRule.PreferGmail : _newestWins.Checked ? ConflictRule.NewestWins : ConflictRule.PreferOutlook,
            OutlookScope = _someOutlook.Checked
                ? new OutlookScope { Mode = ScopeMode.Filtered, Folders = outlookFolders, Categories = outlookCategories }
                : new OutlookScope(),
            GmailScope = _someGmail.Checked ? new GmailScope { Mode = ScopeMode.Filtered, Label = label } : new GmailScope(),
        };
        DialogResult = DialogResult.OK;
    }

    private static RadioButton Radio(string text, string? hint) => new() { Text = text, AutoSize = true, Tag = hint, Margin = new Padding(3, 4, 3, 0) };

    private static Label Hint(RadioButton r) => new WrapLabel { Text = (string)r.Tag!, ForeColor = SystemColors.GrayText, Margin = new Padding(22, 0, 3, 4) };

    private static GroupBox Box(string title, params Control[] content)
    {
        var box = new GroupBox { Text = title, Dock = DockStyle.Fill, AutoSize = true, Padding = new Padding(10), Margin = new Padding(3, 6, 3, 3) };
        var inner = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, AutoSize = true };
        inner.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        inner.Controls.AddRange(content);
        box.Controls.Add(inner);
        return box;
    }
}
