using ContactSync.Core.Engine;
using ContactSync.Core.Infrastructure;
using ContactSync.Core.Model;
using ContactSync.Hosting;
using Microsoft.Extensions.Logging;

namespace ContactSync.Tray;

/// <summary>Connect / reconnect / sign out, with the "that's a different account" check.</summary>
internal sealed class AccountActions(AppHost host, SyncCoordinator sync, ILogger log)
{
    private static readonly TimeSpan SignInTimeout = TimeSpan.FromMinutes(5);

    public static string Name(AccountKind kind) => kind == AccountKind.Microsoft ? "Microsoft 365" : "Google";

    /// <summary>Signs in interactively. Returns true if the account is connected and usable for sync.</summary>
    public async Task<bool> ConnectAsync(IWin32Window? owner, AccountKind kind)
    {
        if (kind == AccountKind.Microsoft && host.TestSourceFile is not null)
        {
            Dialogs.Info(owner, $"Test mode: contacts are read from {host.TestSourceFile} instead of Outlook, so there's no Microsoft account to connect.");
            return true;
        }

        AccountInfo account;
        try
        {
            var message = kind == AccountKind.Microsoft
                ? "Signing in to Microsoft 365…\n\nFinish signing in in the window that opens."
                : "Signing in to Google…\n\nFinish signing in in your web browser, then come back here.\n" +
                  "Pick the Google account your phone uses and leave the contacts permission ticked.\n\n" +
                  "Changed your mind or closed the browser? Click Cancel.";
            account = await BusyDialog.RunAsync(owner, message, ct => SignInAsync(kind, ct), SignInTimeout);
        }
        catch (OperationCanceledException ex)
        {
            log.LogInformation("{Kind} sign-in cancelled: {Reason}", kind, ex.Message);
            return false;
        }
        catch (TimeoutException)
        {
            log.LogInformation("{Kind} sign-in timed out", kind);
            Dialogs.Info(owner, $"Sign-in to {Name(kind)} wasn't finished within {SignInTimeout.TotalMinutes:0} minutes, so ContactSync stopped waiting.\n\nNothing was changed. Try connecting again when you're ready.");
            return false;
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "{Kind} sign-in failed", kind);
            Dialogs.Error(owner, $"Couldn't sign in to {Name(kind)}.", ex);
            return false;
        }

        if (!ConfirmBinding(owner, kind, account)) return false;
        sync.UserResolved($"connected {kind} as {account.DisplayName}");
        return true;
    }

    private async Task<AccountInfo> SignInAsync(AccountKind kind, CancellationToken ct)
    {
        // No ConfigureAwait(false): the Microsoft prompt must start on the UI thread.
        if (kind == AccountKind.Microsoft)
        {
            var auth = await host.MicrosoftAuthAsync();
            await auth.SignInInteractiveAsync(ct);
            return await (await host.SourceAsync()).GetAccountAsync(ct);
        }
        await host.GoogleAuth().SignInInteractiveAsync(ct);
        return await host.Target().GetAccountAsync(ct);
    }

    /// <summary>If the user signed in to a different account than the one this install syncs with, ask before switching.</summary>
    private bool ConfirmBinding(IWin32Window? owner, AccountKind kind, AccountInfo account)
    {
        var (idKey, nameKey) = kind == AccountKind.Microsoft
            ? (StateKeys.MicrosoftAccountId, StateKeys.MicrosoftAccountName)
            : (StateKeys.GoogleAccountId, StateKeys.GoogleAccountName);
        var boundId = host.State.GetValue(idKey);
        if (boundId is null || boundId == account.Id) return true;

        var boundName = host.State.GetValue(nameKey) ?? boundId;
        var switchIt = MessageBox.Show(owner,
            $"You signed in as {account.DisplayName}, but ContactSync is set up to sync with {boundName}.\n\n" +
            $"Switch ContactSync to {account.DisplayName}?\n\n" +
            $"  •  Contacts already copied to {boundName} stay there.\n" +
            "  •  You'll review and approve a first sync again.\n\n" +
            $"Choose No to keep using {boundName}. Then reconnect and pick that account.",
            "Different account", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) == DialogResult.Yes;

        if (!switchIt)
        {
            log.LogWarning("User signed in to {Kind} as {New} but kept the binding to {Old}", kind, account.DisplayName, boundName);
            return false;
        }
        SyncEngine.UnbindAccounts(host.State);
        log.LogWarning("User switched {Kind} from {Old} to {New}; account binding reset", kind, boundName, account.DisplayName);
        return true;
    }

    public async Task SignOutAsync(IWin32Window? owner, AccountKind kind)
    {
        if (!Dialogs.Confirm(owner, $"Sign out of {Name(kind)}?\n\nSyncing stops until you connect again.")) return;
        try
        {
            if (kind == AccountKind.Microsoft) await (await host.MicrosoftAuthAsync()).SignOutAsync();
            else await host.GoogleAuth().SignOutAsync(CancellationToken.None);
            log.LogInformation("Signed out of {Kind}", kind);
        }
        catch (Exception ex)
        {
            Dialogs.Error(owner, $"Couldn't sign out of {Name(kind)}.", ex);
        }
    }

    /// <summary>Who is signed in right now, without any UI. Returns the problem text instead when that fails.</summary>
    public async Task<(AccountInfo? Account, string? Problem)> CheckAsync(AccountKind kind, CancellationToken ct)
    {
        try
        {
            var account = kind == AccountKind.Microsoft
                ? await (await host.SourceAsync().ConfigureAwait(false)).GetAccountAsync(ct).ConfigureAwait(false)
                : await host.Target().GetAccountAsync(ct).ConfigureAwait(false);
            return (account, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, ex is ReconnectRequiredException or NotConfiguredException ? ex.Message : $"Couldn't check: {ex.Message}");
        }
    }
}
