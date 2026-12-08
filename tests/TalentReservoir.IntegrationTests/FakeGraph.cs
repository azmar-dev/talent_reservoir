using System.Text.Json;
using WireMock.Matchers;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using TalentReservoir.Infrastructure.Mail;

namespace TalentReservoir.IntegrationTests;

/// <summary>A fake Microsoft Graph + sign-in endpoint (WireMock.Net) for mail-source tests (doc 10 Phase 3).</summary>
public sealed class FakeGraph : IDisposable
{
    public const string Tenant = "11111111-2222-3333-4444-555555555555";
    public const string ClientId = "66666666-7777-8888-9999-000000000000";
    public const string GoodSecret = "good-secret";
    public const string TenantWideSecret = "tenant-wide-secret";
    private static readonly string[] TenantWideRoles = ["Mail.Read", "User.Read.All"];

    public WireMockServer Server { get; } = WireMockServer.Start();
    public GraphApiSettings Settings => new(new Uri(Server.Url + "/v1.0/"), new Uri(Server.Url + "/"));
    public string Base => Server.Url + "/v1.0";

    public FakeGraph()
    {
        Server.Given(Request.Create().WithPath($"/{Tenant}/oauth2/v2.0/token").UsingPost().WithBody(new WildcardMatcher("*client_secret=" + GoodSecret + "*")))
            .AtPriority(1)
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(new { token_type = "Bearer", access_token = "fake-token", expires_in = 3600 }));
        // An app that was (wrongly) given Mail.Read in Entra ID: the role shows in the token.
        var payload = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new { roles = TenantWideRoles }))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        Server.Given(Request.Create().WithPath($"/{Tenant}/oauth2/v2.0/token").UsingPost().WithBody(new WildcardMatcher("*client_secret=" + TenantWideSecret + "*")))
            .AtPriority(1)
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(new { token_type = "Bearer", access_token = $"eyJhbGciOiJub25lIn0.{payload}.sig", expires_in = 3600 }));
        Server.Given(Request.Create().WithPath($"/{Tenant}/oauth2/v2.0/token").UsingPost())
            .AtPriority(5)
            .RespondWith(Response.Create().WithStatusCode(401).WithBodyAsJson(new
            {
                error = "invalid_client",
                error_description = "AADSTS7000215: Invalid client secret provided. Trace ID: x Correlation ID: y Timestamp: z",
            }));
        Server.Given(Request.Create().WithPath(new WildcardMatcher("/v1.0/users/*/mailFolders/inbox")).UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(new { displayName = "Inbox", totalItemCount = 3 }));
    }

    public static object Message(string id, string subject, DateTimeOffset received, string? internetId = null, bool attachments = false,
        string from = "applicant@example.test") => new
    {
        id,
        internetMessageId = internetId ?? $"<{id}@mail.example.test>",
        subject,
        receivedDateTime = received.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture),
        hasAttachments = attachments,
        bodyPreview = "Please find my CV attached.",
        from = new { emailAddress = new { name = "Sample Applicant", address = from } },
    };

    /// <summary>The first delta request (no token) for the inbox.</summary>
    public void InitialDelta(object page) =>
        Server.Given(Request.Create().WithPath(new WildcardMatcher("/v1.0/users/*/mailFolders/inbox/messages/delta")).WithParam("$select").UsingGet())
            .AtPriority(5).RespondWith(Json(page));

    public void Page(string skipToken, object page) =>
        Server.Given(Request.Create().WithPath(new WildcardMatcher("/v1.0/users/*/mailFolders/inbox/messages/delta")).WithParam("$skiptoken", skipToken).UsingGet())
            .AtPriority(1).RespondWith(Json(page));

    public void Delta(string deltaToken, object page) =>
        Server.Given(Request.Create().WithPath(new WildcardMatcher("/v1.0/users/*/mailFolders/inbox/messages/delta")).WithParam("$deltatoken", deltaToken).UsingGet())
            .AtPriority(1).RespondWith(Json(page));

    public void DeltaGone(string deltaToken) =>
        Server.Given(Request.Create().WithPath(new WildcardMatcher("/v1.0/users/*/mailFolders/inbox/messages/delta")).WithParam("$deltatoken", deltaToken).UsingGet())
            .AtPriority(1).RespondWith(Response.Create().WithStatusCode(410).WithBodyAsJson(new { error = new { code = "SyncStateNotFound", message = "gone" } }));

    public string NextLink(string token) => $"{Base}/users/cv%40example.test/mailFolders/inbox/messages/delta?$skiptoken={token}";
    public string DeltaLink(string token) => $"{Base}/users/cv%40example.test/mailFolders/inbox/messages/delta?$deltatoken={token}";

    public void Attachments(string messageId, object list) =>
        Server.Given(Request.Create().WithPath(new WildcardMatcher($"/v1.0/users/*/messages/{messageId}/attachments")).UsingGet())
            .RespondWith(Json(list));

    public void ItemAttachment(string messageId, string attachmentId, object expanded) =>
        Server.Given(Request.Create().WithPath(new WildcardMatcher($"/v1.0/users/*/messages/{messageId}/attachments/{attachmentId}")).UsingGet())
            .RespondWith(Json(expanded));

    public void AttachmentValue(string messageId, string attachmentId, byte[] bytes) =>
        Server.Given(Request.Create().WithPath(new WildcardMatcher($"/v1.0/users/*/messages/{messageId}/attachments/{attachmentId}/$value")).UsingGet())
            .AtPriority(1).RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/octet-stream").WithBody(bytes));

    private static IResponseBuilder Json(object body) =>
        Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody(JsonSerializer.Serialize(body));

    public IEnumerable<(string Method, string Path)> Requests =>
        Server.LogEntries.Select(e => (e.RequestMessage!.Method, e.RequestMessage.Path));

    public void Dispose() => Server.Stop();
}
