using System.Diagnostics;
using System.Reflection;

namespace ContactSync.Tray;

internal static class Dialogs
{
    public static string Version { get; } =
        typeof(Dialogs).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? typeof(Dialogs).Assembly.GetName().Version?.ToString() ?? "?";

    public static void Error(IWin32Window? owner, string message, Exception? ex = null)
    {
        var text = ex is null ? message : $"{message}\n\n{ex.Message}";
        Show(owner, text, MessageBoxIcon.Error);
    }

    public static void Info(IWin32Window? owner, string message) => Show(owner, message, MessageBoxIcon.Information);

    public static bool Confirm(IWin32Window? owner, string message, string title = "ContactSync") =>
        MessageBox.Show(owner, message, title, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

    private static void Show(IWin32Window? owner, string text, MessageBoxIcon icon) =>
        MessageBox.Show(owner, text, "ContactSync", MessageBoxButtons.OK, icon);

    /// <summary>Opens a folder or file with the default Windows handler.</summary>
    public static void Open(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); }
        catch (Exception ex) { Error(null, $"Couldn't open {path}.", ex); }
    }
}

/// <summary>A label that wraps to its parent's width.</summary>
internal sealed class WrapLabel : Label
{
    public WrapLabel()
    {
        AutoSize = true;
        Margin = new Padding(3, 3, 3, 6);
    }

    protected override void OnParentChanged(EventArgs e)
    {
        base.OnParentChanged(e);
        if (Parent is null) return;
        Parent.Resize += (_, _) => Fit();
        Fit();
    }

    private void Fit()
    {
        if (Parent is null) return;
        var width = Parent.ClientSize.Width - Parent.Padding.Horizontal - Margin.Horizontal - 4;
        MaximumSize = new Size(Math.Max(120, width), 0);
    }
}

/// <summary>
/// "Working on it… [Cancel]" while a sign-in or sync runs. The work starts once the dialog is on
/// screen so the Microsoft sign-in window can be parented to it.
/// </summary>
internal sealed class BusyDialog : Form
{
    private readonly CancellationTokenSource _cts;
    private bool _userCancelled;

    private BusyDialog(string message, TimeSpan timeout)
    {
        _cts = new CancellationTokenSource(timeout);
        Text = "ContactSync";
        Icon = TrayIcons.App;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = false;
        ShowInTaskbar = true;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(16);

        var layout = new TableLayoutPanel { AutoSize = true, ColumnCount = 1, Dock = DockStyle.Fill };
        layout.Controls.Add(new Label { Text = message, AutoSize = true, MaximumSize = new Size(380, 0), Margin = new Padding(0, 0, 0, 12) });
        layout.Controls.Add(new ProgressBar { Style = ProgressBarStyle.Marquee, Width = 380, Height = 16, Margin = new Padding(0, 0, 0, 12) });
        var cancel = new Button { Text = "Cancel", AutoSize = true, Anchor = AnchorStyles.Right, DialogResult = DialogResult.Cancel };
        layout.Controls.Add(cancel);
        Controls.Add(layout);
        CancelButton = cancel;
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (DialogResult != DialogResult.OK)
        {
            _userCancelled = true;
            _cts.Cancel();
        }
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _cts.Dispose();
        base.Dispose(disposing);
    }

    /// <summary>Runs <paramref name="work"/> behind a modal busy dialog. Throws <see cref="OperationCanceledException"/> if the user
    /// cancels, or <see cref="TimeoutException"/> if <paramref name="timeout"/> (default 10 minutes) runs out first.</summary>
    public static async Task<T> RunAsync<T>(IWin32Window? owner, string message, Func<CancellationToken, Task<T>> work, TimeSpan? timeout = null)
    {
        Task<T>? task = null;
        var previousOwner = UiOwner.Handle;
        var limit = timeout ?? TimeSpan.FromMinutes(10);
        bool timedOut;
        using (var dialog = new BusyDialog(message, limit))
        {
            if (owner is null) dialog.TopMost = true;
            dialog.Shown += async (_, _) =>
            {
                UiOwner.Handle = dialog.Handle;
                task = work(dialog._cts.Token);
                try { await task; }
                catch { /* observed below */ }
                if (!dialog.IsDisposed && dialog.Visible)
                {
                    dialog.DialogResult = DialogResult.OK;
                    dialog.Close();
                }
            };
            var result = dialog.ShowDialog(owner);
            UiOwner.Handle = previousOwner;

            if (result != DialogResult.OK || task is null)
            {
                // Let the abandoned work finish (or fail) quietly in the background.
                _ = task?.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
                throw new OperationCanceledException("Cancelled by the user.");
            }
            // The work ended because our timer cancelled it (not the user, and not the work cancelling itself).
            timedOut = dialog._cts.IsCancellationRequested && !dialog._userCancelled;
        }
        try
        {
            return await task;
        }
        catch (OperationCanceledException) when (timedOut)
        {
            throw new TimeoutException($"Stopped waiting after {Minutes(limit)}.");
        }
    }

    private static string Minutes(TimeSpan t) => t.TotalMinutes >= 2 ? $"{t.TotalMinutes:0} minutes" : $"{t.TotalSeconds:0} seconds";
}
