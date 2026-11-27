using System.Runtime.InteropServices;
using ContactSync.Core.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Identity.Client;
using Microsoft.Identity.Client.Broker;
using Microsoft.Identity.Client.Extensions.Msal;

namespace ContactSync.Microsoft;

/// <summary>
/// Microsoft 365 sign-in for the user's own mailbox (delegated permissions only).
/// On Windows it goes through WAM (the Windows sign-in broker): his work account is already
/// registered with Windows (Workplace-joined), so sign-in is usually silent. Elsewhere, or as a
/// fallback, it uses the system browser. The token cache is encrypted (DPAPI on Windows, Keychain on macOS).
/// </summary>
public sealed class MicrosoftAuth
{
    public static readonly string[] Scopes = ["Contacts.ReadWrite", "User.Read"];

    private readonly IPublicClientApplication _app;
    private readonly ILogger _log;

    private MicrosoftAuth(IPublicClientApplication app, ILogger log)
    {
        _app = app;
        _log = log;
    }

    /// <param name="parentWindow">Window handle that owns the sign-in prompt on Windows (the tray app passes its form handle).</param>
    public static async Task<MicrosoftAuth> CreateAsync(MicrosoftSettings settings, AppPaths paths, ILogger log, Func<IntPtr>? parentWindow = null)
    {
        if (!settings.IsConfigured)
            throw new NotConfiguredException("Microsoft app registration isn't set up yet (ContactSync window → Advanced, or: contactsync-cli configure --ms-tenant <id> --ms-client <id>).");

        var builder = PublicClientApplicationBuilder
            .Create(settings.ClientId)
            .WithAuthority(AzureCloudInstance.AzurePublic, settings.TenantId)
            .WithRedirectUri("http://localhost")
            .WithClientName("ContactSync")
            .WithClientVersion(typeof(MicrosoftAuth).Assembly.GetName().Version?.ToString() ?? "0");

        if (OperatingSystem.IsWindows())
        {
            builder = builder
                .WithBroker(new BrokerOptions(BrokerOptions.OperatingSystems.Windows) { Title = "ContactSync" })
                .WithParentActivityOrWindow(parentWindow ?? NativeMethods.GetConsoleWindow);
        }

        var app = builder.Build();

        var storage = new StorageCreationPropertiesBuilder("msal_cache.bin", paths.SecretsDir)
            .WithMacKeyChain("ContactSync", "MsalTokenCache")
            .WithLinuxUnprotectedFile()
            .Build();
        var cacheHelper = await MsalCacheHelper.CreateAsync(storage).ConfigureAwait(false);
        cacheHelper.RegisterCache(app.UserTokenCache);

        return new MicrosoftAuth(app, log);
    }

    /// <summary>Gets a token without any UI. Throws <see cref="ReconnectRequiredException"/> if the user must sign in.</summary>
    public async Task<AuthenticationResult> GetTokenSilentAsync(CancellationToken ct)
    {
        var account = (await _app.GetAccountsAsync().ConfigureAwait(false)).FirstOrDefault();
        if (account is null && OperatingSystem.IsWindows())
            account = PublicClientApplication.OperatingSystemAccount; // the work account Windows already knows about
        if (account is null)
            throw new ReconnectRequiredException(AccountKind.Microsoft, "Not signed in to Microsoft yet.");

        try
        {
            return await _app.AcquireTokenSilent(Scopes, account).ExecuteAsync(ct).ConfigureAwait(false);
        }
        catch (MsalUiRequiredException ex)
        {
            _log.LogWarning("Microsoft sign-in needs user interaction: {Error} ({Classification})", ex.ErrorCode, ex.Classification);
            throw new ReconnectRequiredException(AccountKind.Microsoft, "Microsoft sign-in has expired or needs to be confirmed. Please reconnect.", ex);
        }
    }

    /// <summary>Interactive sign-in (WAM prompt on Windows, system browser elsewhere).</summary>
    public async Task<AuthenticationResult> SignInInteractiveAsync(CancellationToken ct)
    {
        var result = await _app.AcquireTokenInteractive(Scopes)
            .WithPrompt(Prompt.SelectAccount)
            .ExecuteAsync(ct)
            .ConfigureAwait(false);
        _log.LogInformation("Signed in to Microsoft as {User}", result.Account.Username);
        return result;
    }

    /// <summary>Device-code sign-in: shows a code to enter at microsoft.com/devicelogin from any browser. For the admin CLI and remote sessions.</summary>
    public async Task<AuthenticationResult> SignInWithDeviceCodeAsync(Action<string> showMessage, CancellationToken ct)
    {
        var result = await _app.AcquireTokenWithDeviceCode(Scopes, dc =>
            {
                showMessage(dc.Message);
                return Task.CompletedTask;
            })
            .ExecuteAsync(ct)
            .ConfigureAwait(false);
        _log.LogInformation("Signed in to Microsoft as {User}", result.Account.Username);
        return result;
    }

    public async Task SignOutAsync()
    {
        foreach (var account in await _app.GetAccountsAsync().ConfigureAwait(false))
            await _app.RemoveAsync(account).ConfigureAwait(false);
    }

    private static class NativeMethods
    {
        [DllImport("kernel32.dll")]
        public static extern IntPtr GetConsoleWindow();
    }
}
