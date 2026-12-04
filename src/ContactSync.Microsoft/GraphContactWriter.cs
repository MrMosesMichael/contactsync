using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using ContactSync.Core.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Kiota.Abstractions.Serialization;
using Contact = ContactSync.Core.Model.Contact;
using GContact = Microsoft.Graph.Models.Contact;

namespace ContactSync.Microsoft;

/// <summary>A Graph write that failed with an HTTP error.</summary>
public sealed class GraphWriteException(string operation, HttpStatusCode status, string body, TimeSpan? retryAfter)
    : Exception($"{operation} failed: HTTP {(int)status} {status}. {Summarize(body)}")
{
    public HttpStatusCode Status { get; } = status;
    public TimeSpan? RetryAfter { get; } = retryAfter;

    private static string Summarize(string body)
    {
        try { return JsonNode.Parse(body)?["error"]?["message"]?.GetValue<string>() ?? body; }
        catch (System.Text.Json.JsonException) { return body.Length > 300 ? body[..300] : body; }
    }
}

/// <summary>
/// Writes Outlook contacts with plain JSON over HTTP rather than the Graph SDK's models: clearing a field needs an
/// explicit null in the body, which the SDK's serializer leaves out. Responses are parsed with the SDK so they map
/// through <see cref="GraphContactMapper.ToContact"/> exactly like reads.
/// </summary>
internal sealed class GraphContactWriter(MicrosoftAuth auth, ILogger log)
{
    private const string Root = "https://graph.microsoft.com/v1.0";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(100) };

    public async Task<Contact> CreateAsync(Contact desired, string? linkedId, string? folderId, CancellationToken ct)
    {
        var url = folderId is null ? $"{Root}/me/contacts" : $"{Root}/me/contactFolders/{Uri.EscapeDataString(folderId)}/contacts";
        var body = GraphContactMapper.ToGraphBody(desired, linkedId);
        // Not retried after a network error: the contact may have been created even though the response was lost.
        var json = await SendAsync("Create Outlook contact", HttpMethod.Post, url, body, idempotent: false, ct).ConfigureAwait(false);
        return (await ParseAsync(json, desired.FolderPath, ct).ConfigureAwait(false)) with { LinkedId = linkedId };
    }

    public async Task<Contact> UpdateAsync(string id, Contact desired, string? linkedId, CancellationToken ct)
    {
        var body = GraphContactMapper.ToGraphBody(desired, linkedId);
        var json = await SendAsync("Update Outlook contact", HttpMethod.Patch, ContactUrl(id), body, idempotent: true, ct).ConfigureAwait(false);
        return (await ParseAsync(json, desired.FolderPath, ct).ConfigureAwait(false)) with { LinkedId = linkedId };
    }

    public async Task SetLinkAsync(string id, string? linkedId, CancellationToken ct)
    {
        var body = new JsonObject { ["singleValueExtendedProperties"] = GraphContactMapper.LinkJson(linkedId) };
        await SendAsync("Link Outlook contact", HttpMethod.Patch, ContactUrl(id), body, idempotent: true, ct).ConfigureAwait(false);
    }

    public async Task DeleteAsync(string id, CancellationToken ct)
    {
        try
        {
            await SendAsync("Delete Outlook contact", HttpMethod.Delete, ContactUrl(id), body: null, idempotent: true, ct).ConfigureAwait(false);
        }
        catch (GraphWriteException ex) when (ex.Status == HttpStatusCode.NotFound)
        {
            log.LogInformation("Outlook contact was already gone");
        }
    }

    // Immutable IDs address a contact in any folder.
    private static string ContactUrl(string id) => $"{Root}/me/contacts/{Uri.EscapeDataString(id)}";

    private Task<string> SendAsync(string operation, HttpMethod method, string url, JsonObject? body, bool idempotent, CancellationToken ct) =>
        Retry.RunAsync(operation, async c =>
        {
            var token = await auth.GetTokenSilentAsync(c).ConfigureAwait(false);
            using var request = new HttpRequestMessage(method, url);
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.AccessToken);
            request.Headers.Add("Prefer", "IdType=\"ImmutableId\"");
            if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");

            using var response = await Http.SendAsync(request, c).ConfigureAwait(false);
            var text = await response.Content.ReadAsStringAsync(c).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return text;
            throw new GraphWriteException(operation, response.StatusCode, text, response.Headers.RetryAfter?.Delta);
        }, ex => Classify(ex, idempotent), log, ct);

    /// <summary>429 and 503 mean the request wasn't processed, so they're safe to retry for any write. Other 5xx
    /// errors and network drops leave it unknown whether a create happened, so only idempotent writes retry them.</summary>
    private static TimeSpan? Classify(Exception ex, bool idempotent) => ex switch
    {
        GraphWriteException { Status: HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable } w =>
            w.RetryAfter ?? TimeSpan.Zero,
        GraphWriteException { Status: >= HttpStatusCode.InternalServerError } when idempotent => TimeSpan.Zero,
        _ when idempotent && Retry.IsNetworkError(ex) => TimeSpan.Zero,
        _ => null,
    };

    private static async Task<Contact> ParseAsync(string json, string? folderPath, CancellationToken ct)
    {
        var g = await KiotaJsonSerializer.DeserializeAsync(json, GContact.CreateFromDiscriminatorValue, ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Outlook didn't return the contact.");
        return GraphContactMapper.ToContact(g, folderPath);
    }
}
