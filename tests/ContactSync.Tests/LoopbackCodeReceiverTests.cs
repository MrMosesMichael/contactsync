using System.Net.Sockets;
using System.Text;
using ContactSync.Google;
using Google.Apis.Auth.OAuth2.Requests;
using Xunit;

namespace ContactSync.Tests;

public class LoopbackCodeReceiverTests
{
    private static readonly AuthorizationCodeRequestUrl AuthUrl = new(new Uri("https://accounts.example/auth"));

    /// <summary>Plays the browser: opens a raw socket, sends a GET, and optionally closes it without reading the reply.</summary>
    private static async Task<TcpClient> SendAsync(string redirectUri, string target, bool hangUp)
    {
        var uri = new Uri(redirectUri);
        var client = new TcpClient();
        await client.ConnectAsync(uri.Host, uri.Port);
        var request = Encoding.ASCII.GetBytes($"GET {target} HTTP/1.1\r\nHost: {uri.Authority}\r\n\r\n");
        await client.GetStream().WriteAsync(request);
        if (hangUp) client.Close(); // closes without reading the reply
        return client;
    }

    [Fact]
    public async Task Gets_code_even_when_browser_closes_immediately_and_other_requests_come_first()
    {
        using var receiver = new LoopbackCodeReceiver(_ => { });
        var receive = receiver.ReceiveCodeAsync(AuthUrl, CancellationToken.None);

        // A speculative pre-connect that never sends anything, and a favicon request.
        using var idle = new TcpClient();
        var uri = new Uri(receiver.RedirectUri);
        await idle.ConnectAsync(uri.Host, uri.Port);
        using var favicon = await SendAsync(receiver.RedirectUri, "/favicon.ico", hangUp: false);
        // The real redirect, from a browser that's closed straight away.
        using var redirect = await SendAsync(receiver.RedirectUri, "/?state=s1&code=4%2F0Ab-c+d&scope=email", hangUp: true);

        var response = await receive.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("4/0Ab-c d", response.Code);
        Assert.Equal("s1", response.State);
    }

    [Fact]
    public async Task Cancel_on_googles_page_ends_the_wait_as_a_cancellation()
    {
        using var receiver = new LoopbackCodeReceiver(_ => { });
        var receive = receiver.ReceiveCodeAsync(AuthUrl, CancellationToken.None);
        using var redirect = await SendAsync(receiver.RedirectUri, "/?error=access_denied", hangUp: false);

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => receive.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Contains("browser", ex.Message);
    }

    [Fact]
    public async Task Other_errors_are_passed_back_to_the_auth_library()
    {
        using var receiver = new LoopbackCodeReceiver(_ => { });
        var receive = receiver.ReceiveCodeAsync(AuthUrl, CancellationToken.None);
        using var redirect = await SendAsync(receiver.RedirectUri, "/?error=invalid_scope", hangUp: false);

        var response = await receive.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("invalid_scope", response.Error);
    }

    [Fact]
    public async Task Stops_waiting_when_cancelled()
    {
        using var receiver = new LoopbackCodeReceiver(_ => { });
        using var cts = new CancellationTokenSource();
        var receive = receiver.ReceiveCodeAsync(AuthUrl, cts.Token);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => receive.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void Opens_the_browser_with_the_auth_url()
    {
        string? opened = null;
        using var receiver = new LoopbackCodeReceiver(u => opened = u);
        using var cts = new CancellationTokenSource();
        var receive = receiver.ReceiveCodeAsync(AuthUrl, cts.Token);
        Assert.StartsWith("https://accounts.example/auth", opened);
        Assert.Matches(@"^http://127\.0\.0\.1:\d+/$", receiver.RedirectUri);
        cts.Cancel();
    }

    [Theory]
    [InlineData("email%20https://www.googleapis.com/auth/contacts%20openid", "You're signed in")]
    [InlineData("email%20openid", "permission to manage your contacts")]
    public async Task Browser_page_says_when_contacts_permission_was_left_unticked(string scope, string expected)
    {
        const string contacts = "https://www.googleapis.com/auth/contacts";
        using var receiver = new LoopbackCodeReceiver(_ => { }, [contacts]);
        var receive = receiver.ReceiveCodeAsync(AuthUrl, CancellationToken.None);
        using var browser = await SendAsync(receiver.RedirectUri, $"/?code=c1&scope={scope}", hangUp: false);

        // The code is handed over either way; GoogleAuth reports the missing permission in the app too.
        Assert.Equal("c1", (await receive.WaitAsync(TimeSpan.FromSeconds(10))).Code);
        using var reader = new StreamReader(browser.GetStream(), Encoding.UTF8);
        var reply = await reader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains(expected, System.Net.WebUtility.HtmlDecode(reply));
    }

    [Theory]
    [InlineData("/favicon.ico", false)]
    [InlineData("/", false)]
    [InlineData("/?foo=bar", false)]
    [InlineData("/?code=x", true)]
    [InlineData("/?error=access_denied", true)]
    public void Recognises_only_the_redirect(string target, bool isRedirect) =>
        Assert.Equal(isRedirect, LoopbackCodeReceiver.ParseRedirect(target) is not null);
}
