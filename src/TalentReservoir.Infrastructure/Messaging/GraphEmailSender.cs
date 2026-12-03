using System.Net.Http.Json;
using System.Text.Json.Serialization;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Configuration;

namespace TalentReservoir.Infrastructure.Messaging;

/// <summary>
/// Microsoft Graph sendMail from a dedicated no-reply mailbox (doc 06 §1), with client credentials.
/// The app registration's Mail.Send must be limited to that one mailbox (RBAC for Applications).
/// </summary>
public sealed class GraphEmailSender(GraphMailSettings settings, HttpClient http, TimeProvider time) : IEmailSender, IDisposable
{
    private string? _token;
    private DateTimeOffset _tokenExpires;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);

    public string Transport => "graph";

    public void Dispose() => _tokenLock.Dispose();

    public async Task SendAsync(OutgoingEmail email, CancellationToken cancellationToken)
    {
        var token = await GetTokenAsync(cancellationToken);
        var payload = new
        {
            message = new
            {
                subject = email.Subject,
                body = new { contentType = email.HtmlBody is null ? "Text" : "HTML", content = email.HtmlBody ?? email.TextBody },
                toRecipients = new[] { new { emailAddress = new { address = email.To } } },
            },
            saveToSentItems = false,
        };
        using var req = new HttpRequestMessage(HttpMethod.Post,
            new Uri($"https://graph.microsoft.com/v1.0/users/{Uri.EscapeDataString(settings.Sender)}/sendMail"))
        {
            Content = JsonContent.Create(payload),
        };
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        try
        {
            using var resp = await http.SendAsync(req, cancellationToken);
            if (!resp.IsSuccessStatusCode)
                throw new EmailSendException($"Graph sendMail returned {(int)resp.StatusCode}");
        }
        catch (HttpRequestException e)
        {
            throw new EmailSendException("Graph sendMail: network error", e);
        }
    }

    private async Task<string> GetTokenAsync(CancellationToken ct)
    {
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (_token is not null && time.GetUtcNow() < _tokenExpires) return _token;
            using var form = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = settings.ClientId,
                ["client_secret"] = settings.ClientSecret,
                ["scope"] = "https://graph.microsoft.com/.default",
                ["grant_type"] = "client_credentials",
            });
            using var resp = await http.PostAsync(
                new Uri($"https://login.microsoftonline.com/{Uri.EscapeDataString(settings.TenantId)}/oauth2/v2.0/token"), form, ct);
            if (!resp.IsSuccessStatusCode)
                throw new EmailSendException($"Graph token request returned {(int)resp.StatusCode}");
            var body = await resp.Content.ReadFromJsonAsync<TokenResponse>(ct) ?? throw new EmailSendException("Graph token response was empty");
            _token = body.AccessToken;
            _tokenExpires = time.GetUtcNow().AddSeconds(Math.Max(60, body.ExpiresIn - 300));
            return _token;
        }
        catch (HttpRequestException e)
        {
            throw new EmailSendException("Graph token request: network error", e);
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private sealed record TokenResponse([property: JsonPropertyName("access_token")] string AccessToken, [property: JsonPropertyName("expires_in")] int ExpiresIn);
}

/// <summary>No transport configured: messages stay Pending until one is.</summary>
public sealed class DisabledEmailSender : IEmailSender
{
    public string Transport => "none";
    public Task SendAsync(OutgoingEmail email, CancellationToken cancellationToken) => throw new InvalidOperationException("Email is not configured.");
}
