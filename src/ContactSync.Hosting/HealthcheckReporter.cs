using Microsoft.Extensions.Logging;

namespace ContactSync.Hosting;

/// <summary>Tells a remote monitor how syncs are going.</summary>
public interface IHealthReporter
{
    Task SuccessAsync(string message, CancellationToken ct);
    Task FailAsync(string message, CancellationToken ct);
}

/// <summary>
/// Pings a healthchecks.io-style URL: POST {url} on success, POST {url}/fail when the user is needed.
/// If no success arrives within the check's period + grace, the monitor emails whoever set it up.
/// Messages contain counts and error text only, never contact data. Never throws.
/// </summary>
public sealed class HealthcheckReporter(Func<string?> url, ILogger log, HttpMessageHandler? handler = null) : IHealthReporter
{
    private const int MaxMessageLength = 10_000;
    private readonly HttpClient _http = new(handler ?? new SocketsHttpHandler(), disposeHandler: true) { Timeout = TimeSpan.FromSeconds(15) };

    public Task SuccessAsync(string message, CancellationToken ct) => PingAsync("", message, ct);

    public Task FailAsync(string message, CancellationToken ct) => PingAsync("/fail", message, ct);

    private async Task PingAsync(string suffix, string message, CancellationToken ct)
    {
        var baseUrl = url()?.Trim().TrimEnd('/');
        if (string.IsNullOrEmpty(baseUrl)) return;
        if (!Uri.TryCreate(baseUrl + suffix, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
        {
            log.LogWarning("Healthcheck URL isn't a valid http(s) URL; not pinging");
            return;
        }

        try
        {
            using var content = new StringContent(message.Length > MaxMessageLength ? message[..MaxMessageLength] : message);
            using var response = await _http.PostAsync(uri, content, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
                log.LogWarning("Healthcheck ping returned {Status}", (int)response.StatusCode);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("Healthcheck ping failed: {Error}", ex.Message);
        }
    }
}
