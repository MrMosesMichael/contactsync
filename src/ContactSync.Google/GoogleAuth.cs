using System.Net.Http.Headers;
using System.Text.Json;
using ContactSync.Core.Abstractions;
using ContactSync.Core.Infrastructure;
using ContactSync.Core.Model;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Flows;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.PeopleService.v1;
using Google.Apis.Util.Store;
using Microsoft.Extensions.Logging;

namespace ContactSync.Google;

/// <summary>
/// Google sign-in for a personal @gmail.com account using the "Desktop app" OAuth flow
/// (system browser + loopback redirect + PKCE). The refresh token is kept in <see cref="ISecretStore"/>.
/// </summary>
public sealed class GoogleAuth
{
    public static readonly string[] Scopes = [PeopleServiceService.Scope.Contacts, "openid", "email"];
    private const string UserKey = "user";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    private readonly ClientSecrets _secrets;
    private readonly IDataStore _store;
    private readonly ILogger _log;
    private readonly GoogleAuthorizationCodeFlow _silentFlow;

    public GoogleAuth(GoogleSettings settings, ISecretStore secrets, ILogger log)
    {
        if (!settings.IsConfigured)
            throw new NotConfiguredException("Google app registration isn't set up yet (ContactSync window → Advanced, or: contactsync-cli configure --google-client-file <client_secret.json>).");
        _secrets = new ClientSecrets { ClientId = settings.ClientId, ClientSecret = settings.ClientSecret };
        _store = new SecretStoreDataStore(secrets);
        _log = log;
        _silentFlow = new GoogleAuthorizationCodeFlow(new GoogleAuthorizationCodeFlow.Initializer
        {
            ClientSecrets = _secrets,
            Scopes = Scopes,
            DataStore = _store,
        });
    }

    /// <summary>Loads and, if needed, refreshes the stored credential without UI. Throws <see cref="ReconnectRequiredException"/> if the user must sign in.</summary>
    public async Task<UserCredential> GetCredentialSilentAsync(CancellationToken ct)
    {
        var token = await _silentFlow.LoadTokenAsync(UserKey, ct).ConfigureAwait(false);
        if (token?.RefreshToken is null)
            throw new ReconnectRequiredException(AccountKind.Google, "Not signed in to Google yet.");

        EnsureContactsScope(token);
        var credential = new UserCredential(_silentFlow, UserKey, token);
        if (token.IsStale)
        {
            try
            {
                if (!await credential.RefreshTokenAsync(ct).ConfigureAwait(false))
                    throw new ReconnectRequiredException(AccountKind.Google, "Google sign-in could not be refreshed. Please reconnect.");
            }
            catch (TokenResponseException ex) when (IsRevoked(ex))
            {
                await _silentFlow.DeleteTokenAsync(UserKey, ct).ConfigureAwait(false);
                throw new ReconnectRequiredException(AccountKind.Google, "Google access was revoked or has expired. Please reconnect.", ex);
            }
        }
        return credential;
    }

    /// <summary>Opens the browser for Google sign-in. Always shows the account picker and consent, so a refresh token is issued.</summary>
    /// <remarks>The new token is written under a temporary key and only replaces the current one once
    /// sign-in fully succeeds, so a cancelled or failed attempt leaves the existing connection working.</remarks>
    public async Task<UserCredential> SignInInteractiveAsync(CancellationToken ct)
    {
        var pendingKey = "pending-" + Guid.NewGuid().ToString("N");
        var flow = new GoogleAuthorizationCodeFlow(new GoogleAuthorizationCodeFlow.Initializer
        {
            ClientSecrets = _secrets,
            Scopes = Scopes,
            DataStore = _store,
            Prompt = "consent select_account",
        });
        using var receiver = new LoopbackCodeReceiver(requiredScopes: [PeopleServiceService.Scope.Contacts]);
        try
        {
            var pending = await new AuthorizationCodeInstalledApp(flow, receiver)
                .AuthorizeAsync(pendingKey, ct)
                .ConfigureAwait(false);
            EnsureContactsScope(pending.Token);

            await _store.StoreAsync(UserKey, pending.Token).ConfigureAwait(false);
            var credential = new UserCredential(_silentFlow, UserKey, pending.Token);
            var account = await GetAccountAsync(credential, ct).ConfigureAwait(false);
            _log.LogInformation("Signed in to Google as {Email}", account.DisplayName);
            return credential;
        }
        finally
        {
            await _store.DeleteAsync<TokenResponse>(pendingKey).ConfigureAwait(false);
        }
    }

    public async Task SignOutAsync(CancellationToken ct)
    {
        var token = await _silentFlow.LoadTokenAsync(UserKey, ct).ConfigureAwait(false);
        if (token is not null)
        {
            try { await _silentFlow.RevokeTokenAsync(UserKey, token.RefreshToken ?? token.AccessToken, ct).ConfigureAwait(false); }
            catch (Exception ex) { _log.LogWarning("Couldn't revoke Google token (removing locally anyway): {Error}", ex.Message); }
        }
        await _store.DeleteAsync<TokenResponse>(UserKey).ConfigureAwait(false);
    }

    /// <summary>Who is signed in: Google's stable account ID ("sub") and email address.</summary>
    public static async Task<AccountInfo> GetAccountAsync(UserCredential credential, CancellationToken ct)
    {
        var accessToken = await credential.GetAccessTokenForRequestAsync(cancellationToken: ct).ConfigureAwait(false);
        using var req = new HttpRequestMessage(HttpMethod.Get, "https://openidconnect.googleapis.com/v1/userinfo");
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var resp = await Http.SendAsync(req, ct).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
        var sub = doc.RootElement.GetProperty("sub").GetString()!;
        var email = doc.RootElement.TryGetProperty("email", out var e) ? e.GetString() : null;
        return new AccountInfo(sub, email ?? sub);
    }

    /// <summary>Google lets users untick individual permissions on the consent screen. Without contacts access, sync can't work.</summary>
    private static void EnsureContactsScope(TokenResponse token)
    {
        if (token.Scope is { } granted && !granted.Split(' ').Contains(PeopleServiceService.Scope.Contacts))
            throw new ReconnectRequiredException(AccountKind.Google,
                "Google sign-in completed, but permission to manage contacts wasn't granted. Reconnect and leave the contacts box ticked.");
    }

    internal static bool IsRevoked(TokenResponseException ex) =>
        ex.Error?.Error is "invalid_grant" or "unauthorized_client" or "invalid_client";
}
