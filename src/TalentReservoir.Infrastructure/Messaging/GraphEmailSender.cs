using System.Net.Http.Json;
using System.Text.Json.Serialization;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Configuration;

namespace TalentReservoir.Infrastructure.Messaging;

/// <summary>
/// Microsoft Graph sendMail from a dedicated no-reply mailbox (doc 06 §1), with client credentials.
/// The app registration's Mail.Send must be limited to that one mailbox (RBAC for Applications).
/// </summary>
public sealed class GraphEmailSender(GraphMailSettings settings, HttpClient http, TimeProvider time, Uri? graphApi = null, Uri? login = null)
    : IEmailSender, IDisposable
{
    private readonly Uri _graphApi = graphApi ?? new Uri("https://graph.microsoft.com/v1.0/");
    private readonly Uri _login = login ?? new Uri("https://login.microsoftonline.com/");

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
            new Uri(_graphApi, $"users/{Uri.EscapeDataString(settings.Sender)}/sendMail"))
        {
            Content = JsonContent.Create(payload),
        };
        req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
        try
        {
            using var resp = await http.SendAsync(req, cancellationToken);
            if (!resp.IsSuccessStatusCode)
                throw new EmailSendException($"Graph sendMail returned {(int)resp.StatusCode}{SendHint((int)resp.StatusCode)}",
                    serverDown: (int)resp.StatusCode is 401 or 403 or 404 or 429 or >= 500);
        }
        catch (HttpRequestException e)
        {
            throw new EmailSendException("Graph sendMail: network error", e, serverDown: true);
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
                new Uri(_login, $"{Uri.EscapeDataString(settings.TenantId)}/oauth2/v2.0/token"), form, ct);
            if (!resp.IsSuccessStatusCode)
                throw new EmailSendException($"Graph token request returned {(int)resp.StatusCode}: Microsoft refused the tenant ID, client ID or client secret", serverDown: true);
            var body = await resp.Content.ReadFromJsonAsync<TokenResponse>(ct) ?? throw new EmailSendException("Graph token response was empty", serverDown: true);
            _token = body.AccessToken;
            _tokenExpires = time.GetUtcNow().AddSeconds(Math.Max(60, body.ExpiresIn - 300));
            return _token;
        }
        catch (HttpRequestException e)
        {
            throw new EmailSendException("Graph token request: network error", e, serverDown: true);
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    /// <summary>What an admin should check (shown on Admin → System email and kept as the outbox error). No addresses.</summary>
    private static string SendHint(int status) => status switch
    {
        401 or 403 => ": the app may not send as this mailbox. Check the Exchange scope (Mail.Send for this mailbox; a new scope can take an hour)",
        404 => ": the sending mailbox was not found. Check the From address",
        429 => ": Microsoft is throttling, it will retry",
        _ => "",
    };

    private sealed record TokenResponse([property: JsonPropertyName("access_token")] string AccessToken, [property: JsonPropertyName("expires_in")] int ExpiresIn);
}

/// <summary>No transport configured: messages stay Pending until one is.</summary>
public sealed class DisabledEmailSender : IEmailSender
{
    public string Transport => "none";
    public Task SendAsync(OutgoingEmail email, CancellationToken cancellationToken) => throw new InvalidOperationException("Email is not configured.");
}
