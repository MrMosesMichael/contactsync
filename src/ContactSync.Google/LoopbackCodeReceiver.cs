using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Google.Apis.Auth.OAuth2;
using Google.Apis.Auth.OAuth2.Requests;
using Google.Apis.Auth.OAuth2.Responses;

namespace ContactSync.Google;

/// <summary>
/// Receives the OAuth redirect on http://127.0.0.1:{port}/ after browser sign-in.
/// </summary>
/// <remarks>
/// Replaces the library's LocalServerCodeReceiver to be more forgiving:
/// <list type="bullet">
/// <item>The code is captured <i>before</i> the "you can close this tab" page is written, so closing
/// the browser quickly can't lose it.</item>
/// <item>Each connection is handled independently, so browser pre-connects, favicon requests or
/// half-open sockets can't block the real redirect.</item>
/// <item>Choosing Cancel on Google's page (error=access_denied) ends the wait right away as a cancellation.</item>
/// <item>If the user unticked a required permission on Google's consent screen, the page says so and what to do,
/// instead of claiming success (the app still gets the code and reports the same problem).</item>
/// </list>
/// </remarks>
public sealed class LoopbackCodeReceiver : ICodeReceiver, IDisposable
{
    private static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(30);
    private readonly TcpListener _listener;
    private readonly Action<string> _openBrowser;
    private readonly IReadOnlyList<string> _requiredScopes;

    /// <param name="openBrowser">Opens the sign-in URL; defaults to the system browser.</param>
    /// <param name="requiredScopes">Scopes the app can't work without, checked against the redirect's granted "scope" list.</param>
    public LoopbackCodeReceiver(Action<string>? openBrowser = null, IReadOnlyList<string>? requiredScopes = null)
    {
        _requiredScopes = requiredScopes ?? [];
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        RedirectUri = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}/";
        _openBrowser = openBrowser ?? OpenSystemBrowser;
    }

    public string RedirectUri { get; }

    public async Task<AuthorizationCodeResponseUrl> ReceiveCodeAsync(AuthorizationCodeRequestUrl url, CancellationToken ct)
    {
        var result = new TaskCompletionSource<AuthorizationCodeResponseUrl>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var reg = ct.Register(() => result.TrySetCanceled(ct));
        var acceptLoop = AcceptLoopAsync(result, stop.Token);

        _openBrowser(url.Build().AbsoluteUri);
        try
        {
            return await result.Task.ConfigureAwait(false);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await acceptLoop.ConfigureAwait(false);
        }
    }

    private async Task AcceptLoopAsync(TaskCompletionSource<AuthorizationCodeResponseUrl> result, CancellationToken ct)
    {
        try
        {
            while (!result.Task.IsCompleted)
            {
                var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                // Not awaited: an idle browser connection must not hold up the real redirect, or sign-in
                // completing once the code has arrived. Each handler ends on its own (read timeout).
                _ = HandleAsync(client, result, _requiredScopes);
            }
        }
        catch (Exception) when (ct.IsCancellationRequested || result.Task.IsCompleted) { }
        catch (Exception ex) { result.TrySetException(ex); }
    }

    private static async Task HandleAsync(TcpClient client, TaskCompletionSource<AuthorizationCodeResponseUrl> result, IReadOnlyList<string> requiredScopes)
    {
        using var _ = client;
        using var timeout = new CancellationTokenSource(ReadTimeout);
        try
        {
            var stream = client.GetStream();
            var target = await ReadRequestTargetAsync(stream, timeout.Token).ConfigureAwait(false);
            var query = target is null ? null : ParseRedirect(target);
            if (query is null)
            {
                await WriteAsync(stream, "404 Not Found", "Not found.", timeout.Token).ConfigureAwait(false);
                return;
            }

            // Capture first; writing the reply below is best-effort.
            string page;
            if (query.TryGetValue("error", out var error))
            {
                if (error == "access_denied")
                {
                    result.TrySetException(new OperationCanceledException("Google sign-in was cancelled in the browser."));
                    page = "Sign-in cancelled. You can close this tab.";
                }
                else
                {
                    result.TrySetResult(new AuthorizationCodeResponseUrl(query));
                    page = "Sign-in didn't complete. You can close this tab and try again from ContactSync.";
                }
            }
            else
            {
                result.TrySetResult(new AuthorizationCodeResponseUrl(query));
                page = MissingScopes(query, requiredScopes)
                    ? MissingPermissionPage
                    : "You're signed in. You can close this tab and go back to ContactSync.";
            }
            await WriteAsync(stream, "200 OK", page, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Browser went away, timed out, or sent garbage: ignore this connection.
        }
    }

    internal const string MissingPermissionPage =
        "ContactSync wasn't given permission to manage your contacts, so it can't sync yet.\n\n" +
        "Google shows each permission with a checkbox. Close this tab, go back to ContactSync and connect Google again, " +
        "and this time tick the box next to \"See, edit, download, and permanently delete your contacts\" before you click Continue.";

    /// <summary>True when Google reported the granted scopes and a required one isn't among them.</summary>
    internal static bool MissingScopes(IReadOnlyDictionary<string, string> query, IReadOnlyList<string> required)
    {
        if (required.Count == 0 || !query.TryGetValue("scope", out var scope)) return false;
        var granted = scope.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return required.Any(r => !granted.Contains(r, StringComparer.Ordinal));
    }

    /// <summary>Reads the request head and returns the request target ("/?code=…"), or null.</summary>
    private static async Task<string?> ReadRequestTargetAsync(NetworkStream stream, CancellationToken ct)
    {
        var buffer = new byte[16 * 1024];
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await stream.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
            if (n == 0) break;
            read += n;
            if (buffer.AsSpan(0, read).IndexOf("\r\n\r\n"u8) >= 0) break;
        }
        var head = Encoding.ASCII.GetString(buffer, 0, read);
        var lineEnd = head.IndexOf("\r\n", StringComparison.Ordinal);
        var parts = (lineEnd >= 0 ? head[..lineEnd] : head).Split(' ');
        return parts.Length >= 2 && parts[0] == "GET" ? parts[1] : null;
    }

    /// <summary>The query parameters if <paramref name="target"/> is the OAuth redirect, otherwise null.</summary>
    internal static Dictionary<string, string>? ParseRedirect(string target)
    {
        var q = target.IndexOf('?');
        var path = q >= 0 ? target[..q] : target;
        if (path != "/") return null;
        var query = new Dictionary<string, string>(StringComparer.Ordinal);
        if (q >= 0)
        {
            foreach (var pair in target[(q + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = pair.IndexOf('=');
                var key = Decode(eq >= 0 ? pair[..eq] : pair);
                query[key] = eq >= 0 ? Decode(pair[(eq + 1)..]) : "";
            }
        }
        return query.ContainsKey("code") || query.ContainsKey("error") ? query : null;

        static string Decode(string s) => Uri.UnescapeDataString(s.Replace('+', ' '));
    }

    private static async Task WriteAsync(NetworkStream stream, string status, string message, CancellationToken ct)
    {
        var html = "<!doctype html><html><head><meta charset=\"utf-8\"><title>ContactSync</title></head>" +
                   "<body style=\"font-family:Segoe UI,system-ui,sans-serif;margin:3em;font-size:1.2em;max-width:40em;line-height:1.5\"><p>" +
                   string.Join("</p><p>", message.Split("\n\n").Select(WebUtility.HtmlEncode)) + "</p></body></html>";
        var body = Encoding.UTF8.GetBytes(html);
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nConnection: close\r\nCache-Control: no-store\r\n\r\n");
        await stream.WriteAsync(head, ct).ConfigureAwait(false);
        await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static void OpenSystemBrowser(string url)
    {
        if (OperatingSystem.IsWindows()) Process.Start(new ProcessStartInfo(url) { UseShellExecute = true })?.Dispose();
        else if (OperatingSystem.IsMacOS()) Process.Start("open", [url])?.Dispose();
        else Process.Start("xdg-open", [url])?.Dispose();
    }

    public void Dispose() => _listener.Stop();
}
