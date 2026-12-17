using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Messaging;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Messaging;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.IntegrationTests;

/// <summary>Admin → System email (ADR 0029): write-only secret, step-up, re-entry on account change, host guard, Worker test.</summary>
[Collection(PostgresGroup.Name)]
public sealed class EmailSettingsTests : IDisposable
{
    private const string GraphSecret = "graph-secret-VALUE-0123456789";
    private readonly RecordingResolver _senders = new();
    private readonly TestApi _api;

    public EmailSettingsTests(PostgresFixture pg) => _api = new TestApi(pg, services: s =>
    {
        // The Worker side, in the test host: the tester with a recording sender instead of a real server.
        s.AddSingleton<IEmailSenderResolver>(_senders);
        s.AddScoped<EmailTestDue>();
        s.AddScoped<EmailSettingsTester>();
    });

    public void Dispose() => _api.Dispose();

    private sealed class RecordingResolver : IEmailSenderResolver
    {
        public List<OutgoingEmail> Sent { get; } = [];
        public string? FailWith { get; set; }

        public Task<IEmailSender> ForOrgAsync(Guid? orgId, CancellationToken ct) => Task.FromResult<IEmailSender>(new Sender(this));

        private sealed class Sender(RecordingResolver owner) : IEmailSender
        {
            public string Transport => "smtp";

            public Task SendAsync(OutgoingEmail email, CancellationToken cancellationToken)
            {
                if (owner.FailWith is { } reason) throw new EmailSendException(reason);
                owner.Sent.Add(email);
                return Task.CompletedTask;
            }
        }
    }

    private static object Graph(string? secret, string clientId = "11111111-2222-3333-4444-555555555555") => new
    {
        transport = "Graph", fromAddress = "no-reply@example.test", graphTenantId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
        graphClientId = clientId, secret,
    };

    private static object Smtp(string host, int port, string? username = "mailer@example.test", string? secret = "pw-123") => new
    {
        transport = "Smtp", fromAddress = "no-reply@example.test", smtpHost = host, smtpPort = port, smtpSecurity = "StartTls",
        smtpUsername = username, secret,
    };

    private static async Task<Dictionary<string, string[]>> ErrorsAsync(HttpResponseMessage resp)
    {
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        var json = await resp.Content.ReadFromJsonAsync<JsonElement>();
        return json.GetProperty("errors").Deserialize<Dictionary<string, string[]>>()!;
    }

    private static async Task StepUpAsync(SignedInUser admin) => await TestClient.EnsureAsync(
        await admin.Client.PostAsync("/api/auth/step-up", new { password = TestApi.Password, code = TestApi.CurrentCode(admin.Secret) }), HttpStatusCode.OK);

    private Task<EmailSettings?> RowAsync(Guid org) => _api.InScopeAsync(sp =>
    {
        sp.GetRequiredService<ITenantContext>().SetTenant(org);
        return sp.GetRequiredService<AppDbContext>().EmailSettings.AsNoTracking().SingleOrDefaultAsync();
    });

    [Fact]
    public async Task Only_admins_see_it_and_saving_needs_step_up()
    {
        var org = await _api.CreateOrgAsync();
        var recruiter = await _api.CreateUserAsync(org, Roles.Recruiter);
        Assert.Equal(HttpStatusCode.Forbidden, (await recruiter.Client.GetAsync("/api/admin/email")).StatusCode);

        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var view = await admin.Client.GetJsonAsync("/api/admin/email");
        Assert.Equal("ServerDefault", view.GetProperty("transport").GetString());
        Assert.False(view.GetProperty("secretSet").GetBoolean());

        var refused = await admin.Client.PutAsync("/api/admin/email", Graph(GraphSecret));
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("step_up_required", await TestClient.ProblemCodeAsync(refused));
        Assert.Null(await RowAsync(org));
    }

    [Fact]
    public async Task The_secret_is_encrypted_never_returned_or_audited_and_needed_again_when_the_account_changes()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        await StepUpAsync(admin);

        Assert.Contains("secret", (await ErrorsAsync(await admin.Client.PutAsync("/api/admin/email", Graph(null)))).Keys);

        var saved = await admin.Client.PutAsync("/api/admin/email", Graph(GraphSecret));
        await TestClient.EnsureAsync(saved, HttpStatusCode.OK);
        var body = await saved.Content.ReadAsStringAsync();
        Assert.DoesNotContain(GraphSecret, body, StringComparison.Ordinal);
        Assert.True(JsonDocument.Parse(body).RootElement.GetProperty("secretSet").GetBoolean());

        var row = await RowAsync(org);
        Assert.Equal(EmailTransport.Graph, row!.Transport);
        Assert.DoesNotContain(GraphSecret, Encoding.UTF8.GetString(row.SecretEncrypted!), StringComparison.Ordinal);
        var plain = await _api.InScopeAsync(sp => Task.FromResult(sp.GetRequiredService<EmailSettingsSecrets>().Unprotect(org, row.Id, row.SecretEncrypted!)));
        Assert.Equal(GraphSecret, plain);
        var audit = await _api.InScopeAsync(sp =>
        {
            sp.GetRequiredService<ITenantContext>().SetTenant(org);
            return sp.GetRequiredService<AppDbContext>().AuditLog.AsNoTracking().Where(a => a.OrgId == org && a.Action == AuditActions.EmailSettingsChanged)
                .Select(a => a.DetailsJson).ToListAsync();
        });
        Assert.Single(audit);
        Assert.DoesNotContain(GraphSecret, audit[0]!, StringComparison.Ordinal);

        // Same account, no secret: the saved one is kept.
        await TestClient.EnsureAsync(await admin.Client.PutAsync("/api/admin/email", Graph(null)), HttpStatusCode.OK);
        Assert.Equal(row.SecretEncrypted, (await RowAsync(org))!.SecretEncrypted);

        // Another app (or transport): the saved secret is never sent there, it must be entered again.
        Assert.Contains("secret", (await ErrorsAsync(await admin.Client.PutAsync("/api/admin/email",
            Graph(null, clientId: "99999999-2222-3333-4444-555555555555")))).Keys);
        Assert.Contains("secret", (await ErrorsAsync(await admin.Client.PutAsync("/api/admin/email", Smtp("smtp.example.com", 587, secret: null)))).Keys);
        Assert.Contains("secret", (await ErrorsAsync(await admin.Client.PutAsync("/api/admin/email", new
        {
            transport = "Graph", fromAddress = "someone-else@example.test", graphTenantId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee",
            graphClientId = "11111111-2222-3333-4444-555555555555",
        }))).Keys); // another sending mailbox

        // Back to the server default: everything, the secret included, is removed.
        await TestClient.EnsureAsync(await admin.Client.PutAsync("/api/admin/email", new { transport = "ServerDefault" }), HttpStatusCode.OK);
        row = await RowAsync(org);
        Assert.Equal(EmailTransport.ServerDefault, row!.Transport);
        Assert.Null(row.SecretEncrypted);
        Assert.Null(row.GraphClientId);
    }

    [Fact]
    public async Task Smtp_hosts_must_be_public_on_a_submission_port()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        await StepUpAsync(admin);

        Assert.Contains("smtpHost", (await ErrorsAsync(await admin.Client.PutAsync("/api/admin/email", Smtp("10.0.0.5", 587)))).Keys);
        Assert.Contains("smtpHost", (await ErrorsAsync(await admin.Client.PutAsync("/api/admin/email", Smtp("postgres", 587)))).Keys);
        Assert.Contains("smtpPort", (await ErrorsAsync(await admin.Client.PutAsync("/api/admin/email", Smtp("smtp.example.com", 5432)))).Keys);
        Assert.Contains("smtpSecurity", (await ErrorsAsync(await admin.Client.PutAsync("/api/admin/email",
            new { transport = "Smtp", fromAddress = "no-reply@example.test", smtpHost = "smtp.example.com", smtpPort = 587, smtpSecurity = "None" }))).Keys);

        await TestClient.EnsureAsync(await admin.Client.PutAsync("/api/admin/email", Smtp("smtp.example.com", 587)), HttpStatusCode.OK);
        // A relay without sign-in stores no secret.
        await TestClient.EnsureAsync(await admin.Client.PutAsync("/api/admin/email", Smtp("relay.example.com", 25, username: null, secret: null)), HttpStatusCode.OK);
        Assert.Null((await RowAsync(org))!.SecretEncrypted);
    }

    [Fact]
    public async Task Send_test_email_goes_to_the_requesting_admin_through_the_worker_and_reports_the_result()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);

        var queued = await admin.Client.PostAsync("/api/admin/email/test");
        await TestClient.EnsureAsync(queued, HttpStatusCode.Accepted);
        Assert.Equal("Pending", (await queued.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("testStatus").GetString());
        await RunWorkerTestsAsync();

        var view = await admin.Client.GetJsonAsync("/api/admin/email");
        Assert.Equal("Succeeded", view.GetProperty("testStatus").GetString());
        var mail = Assert.Single(_senders.Sent, m => m.To == admin.Email);
        Assert.Contains("test", mail.Subject, StringComparison.OrdinalIgnoreCase);

        // No flood of test emails from the org's mailbox.
        var tooSoon = await admin.Client.PostAsync("/api/admin/email/test");
        Assert.Equal(HttpStatusCode.TooManyRequests, tooSoon.StatusCode);
        await _api.InScopeAsync(sp =>
        {
            sp.GetRequiredService<ITenantContext>().SetTenant(org);
            return sp.GetRequiredService<AppDbContext>().EmailSettings
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.TestRequestedAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
        });

        // A failure is shown as the sender reported it.
        _senders.FailWith = "Graph sendMail returned 403: the app may not send as this mailbox";
        await TestClient.EnsureAsync(await admin.Client.PostAsync("/api/admin/email/test"), HttpStatusCode.Accepted);
        await RunWorkerTestsAsync();
        view = await admin.Client.GetJsonAsync("/api/admin/email");
        Assert.Equal("Failed", view.GetProperty("testStatus").GetString());
        Assert.Equal(_senders.FailWith, view.GetProperty("testMessage").GetString());
    }

    [Fact]
    public async Task A_test_no_worker_picks_up_is_shown_as_stalled_and_can_be_sent_again()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        await TestClient.EnsureAsync(await admin.Client.PostAsync("/api/admin/email/test"), HttpStatusCode.Accepted);
        Assert.False((await admin.Client.GetJsonAsync("/api/admin/email")).GetProperty("testStalled").GetBoolean());

        // No Worker ran (e.g. it fails to start): after the wait the page says so.
        await _api.InScopeAsync(sp =>
        {
            sp.GetRequiredService<ITenantContext>().SetTenant(org);
            return sp.GetRequiredService<AppDbContext>().EmailSettings
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.TestRequestedAt, DateTimeOffset.UtcNow.AddMinutes(-3)));
        });
        var view = await admin.Client.GetJsonAsync("/api/admin/email");
        Assert.Equal("Pending", view.GetProperty("testStatus").GetString());
        Assert.True(view.GetProperty("testStalled").GetBoolean());

        // Asking again queues a fresh test.
        var again = await admin.Client.PostAsync("/api/admin/email/test");
        await TestClient.EnsureAsync(again, HttpStatusCode.Accepted);
        Assert.False((await again.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("testStalled").GetBoolean());
        await RunWorkerTestsAsync();
        Assert.Equal("Succeeded", (await admin.Client.GetJsonAsync("/api/admin/email")).GetProperty("testStatus").GetString());
    }

    private async Task RunWorkerTestsAsync()
    {
        var orgs = await _api.InScopeAsync(sp => sp.GetRequiredService<EmailTestDue>().OrgsAsync(default));
        foreach (var org in orgs)
            await _api.InScopeAsync(async sp =>
            {
                sp.GetRequiredService<ITenantContext>().SetTenant(org);
                await sp.GetRequiredService<EmailSettingsTester>().TestAsync(default);
                return 0;
            });
    }
}
