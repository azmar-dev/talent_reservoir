using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Mail;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Mail;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.IntegrationTests;

/// <summary>
/// Phase 12: the Gmail source against an in-memory Gmail API (<see cref="FakeGmail"/>). Acceptance: a Gmail mailbox
/// ingests correctly with no duplicates. Also: both sign-in methods, the consent flow and read-only access.
/// </summary>
[Collection(PostgresGroup.Name)]
public sealed class GmailSourceTests : IAsyncDisposable
{
    private readonly FakeGmail _gmail = new();
    private readonly TestApi _api;
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.7\n% synthetic CV\n%%EOF\n");

    public GmailSourceTests(PostgresFixture pg)
    {
        _api = new TestApi(pg, services: s => s.AddMailIngestion(GraphApiSettings.Default, MailSyncSettings.Default, _gmail.Settings));
    }

    public async ValueTask DisposeAsync()
    {
        _api.Dispose();
        await _gmail.DisposeAsync();
    }

    // ---- helpers -------------------------------------------------------------------------------------

    private async Task<SignedInUser> AdminAsync(Guid org)
    {
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        await TestClient.EnsureAsync(await admin.Client.PostAsync("/api/auth/step-up", new { password = TestApi.Password, code = TestApi.CurrentCode(admin.Secret) }), HttpStatusCode.OK);
        return admin;
    }

    private static object ServiceAccountBody(string json, string folder = "INBOX") => new
    {
        name = "Gmail CVs", kind = "Gmail", address = FakeGmail.Mailbox, folder, mode = "Both",
        gmail = new { method = "ServiceAccount", serviceAccountJson = json },
    };

    private static object OAuthBody() => new
    {
        name = "Personal Gmail", kind = "Gmail", address = FakeGmail.Mailbox, folder = "INBOX", mode = "Both",
        gmail = new { method = "OAuthConsent", clientId = FakeGmail.ClientId, clientSecret = FakeGmail.ClientSecret },
    };

    private async Task RunTestsAsync() => await _api.InScopeAsync(async sp =>
    {
        foreach (var c in await sp.GetRequiredService<MailSourceClaimer>().ClaimTestsAsync(50, default))
        {
            await using var scope = _api.Factory.Services.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(c.OrgId);
            await scope.ServiceProvider.GetRequiredService<MailSourceTester>().TestAsync(c.Id, default);
        }
        return 0;
    });

    /// <summary>Syncs until the source has nothing more (a pass is limited in pages).</summary>
    private async Task SyncAllAsync(Guid org, Guid source)
    {
        for (var i = 0; i < 20; i++)
        {
            var r = await _api.InScopeAsync(sp =>
            {
                sp.GetRequiredService<ITenantContext>().SetTenant(org);
                return sp.GetRequiredService<MailSyncer>().SyncAsync(source, default);
            });
            if (r is not { HasMore: true }) return;
        }
        throw new InvalidOperationException("The sync did not settle.");
    }

    private Task<List<MailMessage>> MessagesAsync(Guid org, Guid source) => _api.InScopeAsync(sp =>
    {
        sp.GetRequiredService<ITenantContext>().SetTenant(org);
        return sp.GetRequiredService<AppDbContext>().MailMessages.AsNoTracking().Where(m => m.SourceId == source).OrderBy(m => m.ReceivedAt).ToListAsync();
    });

    private Task<MailSource> SourceAsync(Guid org, Guid source) => _api.InScopeAsync(sp =>
    {
        sp.GetRequiredService<ITenantContext>().SetTenant(org);
        return sp.GetRequiredService<AppDbContext>().MailSources.AsNoTracking().SingleAsync(s => s.Id == source);
    });

    private async Task<Guid> EnabledServiceAccountSourceAsync(Guid org, string folder = "INBOX")
    {
        var admin = await AdminAsync(org);
        var created = await admin.Client.PostJsonAsync("/api/admin/mail-sources", ServiceAccountBody(_gmail.ServiceAccountJson(), folder));
        var id = created.GetProperty("id").GetGuid();
        await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/admin/mail-sources/{id}/test"), HttpStatusCode.Accepted);
        await RunTestsAsync();
        var tested = await admin.Client.GetJsonAsync($"/api/admin/mail-sources/{id}");
        Assert.True(tested.GetProperty("testStatus").GetString() == "Succeeded", tested.GetProperty("testMessage").GetString());
        await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/admin/mail-sources/{id}/enable"), HttpStatusCode.OK);
        return id;
    }

    // ---- acceptance: ingest, no duplicates -----------------------------------------------------------

    [Fact]
    public async Task A_gmail_mailbox_ingests_correctly_with_no_duplicates()
    {
        var org = await _api.CreateOrgAsync();
        var withCv = _gmail.Add("Application – Accountant", Now.AddMinutes(-30), files: [new("cv.pdf", "application/pdf", Pdf)]);
        var forwarded = _gmail.Add("Fwd: CV", Now.AddMinutes(-20), nested: [new("inner-cv.pdf", "application/pdf", Pdf)]);
        var plain = _gmail.Add("A question", Now.AddMinutes(-10));
        for (var i = 0; i < 150; i++) _gmail.Add($"Bulk {i}", Now.AddHours(-5).AddMinutes(i)); // more than one page
        _gmail.Add("Not for us", Now.AddMinutes(-5), label: "Label_7");

        var source = await EnabledServiceAccountSourceAsync(org);
        await SyncAllAsync(org, source);
        var first = await MessagesAsync(org, source);
        Assert.Equal(153, first.Count);
        Assert.Equal(first.Count, first.Select(m => m.ProviderMessageId).Distinct().Count());

        var cv = first.Single(m => m.ProviderMessageId == withCv);
        Assert.Equal("Application – Accountant", cv.Subject);
        Assert.Equal("applicant@example.test", cv.FromAddress);
        Assert.Equal("Sample Applicant", cv.FromName);
        Assert.Equal($"<{withCv}@mail.example.test>", cv.InternetMessageId);
        Assert.Equal("Please find my CV attached & thanks", cv.BodyTextSnippet);
        Assert.Equal(1, cv.AttachmentCount);
        Assert.Equal(1, first.Single(m => m.ProviderMessageId == forwarded).AttachmentCount); // the file inside the attached email
        Assert.Equal(0, first.Single(m => m.ProviderMessageId == plain).AttachmentCount);
        Assert.InRange(cv.ReceivedAt, Now.AddMinutes(-31), Now.AddMinutes(-29));

        // Syncing again stores nothing new; new mail comes through history, once.
        await SyncAllAsync(org, source);
        Assert.Equal(153, (await MessagesAsync(org, source)).Count);
        var later = _gmail.Add("CV, second try", Now.AddMinutes(-1), files: [new("cv2.pdf", "application/pdf", Pdf)]);
        await SyncAllAsync(org, source);
        await SyncAllAsync(org, source);
        var after = await MessagesAsync(org, source);
        Assert.Equal(154, after.Count);
        Assert.Single(after, m => m.ProviderMessageId == later);
        Assert.Equal(GmailSyncState.History, GmailSyncState.Parse((await SourceAsync(org, source)).SyncState).Phase);

        // An expired history position lists the label again, and still duplicates nothing.
        _gmail.HistoryExpired = true;
        _gmail.Add("While expired", Now);
        await SyncAllAsync(org, source);
        _gmail.HistoryExpired = false;
        await SyncAllAsync(org, source);
        var final = await MessagesAsync(org, source);
        Assert.Equal(155, final.Count);
        Assert.Equal(final.Count, final.Select(m => m.ProviderMessageId).Distinct().Count());

        // Read-only (rule 6): Gmail only ever saw GETs.
        Assert.All(_gmail.GmailMethods(), m => Assert.Equal("GET", m));
    }

    [Fact]
    public async Task Attachments_are_read_by_part_including_files_inside_attached_emails()
    {
        var org = await _api.CreateOrgAsync();
        var inner = Encoding.ASCII.GetBytes("%PDF-1.4\n% inner\n%%EOF\n");
        var id = _gmail.Add("Fwd: CV", Now, files: [new("cover.pdf", "application/pdf", Pdf), new("logo.png", "image/png", [1, 2, 3], Inline: true)],
            nested: [new("inner-cv.pdf", "application/pdf", inner)]);
        var source = await EnabledServiceAccountSourceAsync(org);
        var (list, bytes) = await _api.InScopeAsync(async sp =>
        {
            sp.GetRequiredService<ITenantContext>().SetTenant(org);
            var src = await sp.GetRequiredService<AppDbContext>().MailSources.AsNoTracking().SingleAsync(s => s.Id == source);
            var config = sp.GetRequiredService<MailSourceSecrets>().ConfigOf(src);
            var gmail = sp.GetRequiredService<GmailMailSource>();
            var attachments = await gmail.ListAttachmentsAsync(config, id, default);
            var nested = attachments.Single(a => a.Nested);
            await using var stream = await gmail.OpenAttachmentAsync(config, id, nested.Id, default);
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            return (attachments, ms.ToArray());
        });
        Assert.Equal(["cover.pdf", "logo.png", "inner-cv.pdf"], list.Select(a => a.Name));
        Assert.True(list.Single(a => a.Name == "logo.png").IsInline);
        Assert.DoesNotContain(list, a => a.Name.EndsWith(".eml", StringComparison.Ordinal)); // the attached email itself is not a file
        Assert.Equal(inner, bytes);
    }

    [Fact]
    public async Task A_user_label_is_found_by_name()
    {
        var org = await _api.CreateOrgAsync();
        _gmail.Add("In the inbox", Now.AddMinutes(-3));
        var labelled = _gmail.Add("Labelled CV", Now.AddMinutes(-2), label: "Label_7");
        var source = await EnabledServiceAccountSourceAsync(org, folder: "Applications");
        await SyncAllAsync(org, source);
        Assert.Equal([labelled], (await MessagesAsync(org, source)).Select(m => m.ProviderMessageId));
    }

    // ---- sign-in methods ----------------------------------------------------------------------------

    [Fact]
    public async Task A_service_account_key_is_checked_and_never_returned()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await AdminAsync(org);
        var bad = await admin.Client.PostAsync("/api/admin/mail-sources", ServiceAccountBody("{\"type\":\"authorized_user\"}"));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        var created = await admin.Client.PostJsonAsync("/api/admin/mail-sources", ServiceAccountBody(_gmail.ServiceAccountJson()));
        var raw = created.GetRawText();
        Assert.DoesNotContain("PRIVATE KEY", raw, StringComparison.Ordinal);
        Assert.Equal(FakeGmail.ServiceAccount, created.GetProperty("clientId").GetString());
        Assert.Equal("ServiceAccount", created.GetProperty("authMethod").GetString());
        Assert.StartsWith("Service account key 01234567", created.GetProperty("credentialSummary").GetString(), StringComparison.Ordinal);

        // Another org's key would not verify: a key for another account fails the test with Google's reason.
        var other = new FakeGmail();
        await using (other)
        {
            var id = created.GetProperty("id").GetGuid();
            await TestClient.EnsureAsync(await admin.Client.PutAsync($"/api/admin/mail-sources/{id}", new
            {
                name = "Gmail CVs", address = FakeGmail.Mailbox, folder = "INBOX", mode = "Both",
                gmail = new { method = "ServiceAccount", serviceAccountJson = other.ServiceAccountJson() },
            }), HttpStatusCode.OK);
            await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/admin/mail-sources/{id}/test"), HttpStatusCode.Accepted);
            await RunTestsAsync();
            var tested = await admin.Client.GetJsonAsync($"/api/admin/mail-sources/{id}");
            Assert.Equal("Failed", tested.GetProperty("testStatus").GetString());
            Assert.Contains("unauthorized_client", tested.GetProperty("testMessage").GetString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task An_admin_connects_a_google_account_with_consent()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await AdminAsync(org);
        var created = await admin.Client.PostJsonAsync("/api/admin/mail-sources", OAuthBody());
        var id = created.GetProperty("id").GetGuid();
        Assert.DoesNotContain(FakeGmail.ClientSecret, created.GetRawText(), StringComparison.Ordinal);
        Assert.Contains("not connected", created.GetProperty("credentialSummary").GetString(), StringComparison.Ordinal);

        // Testing before consent explains what is missing.
        await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/admin/mail-sources/{id}/test"), HttpStatusCode.Accepted);
        await RunTestsAsync();
        Assert.Contains("not connected", (await admin.Client.GetJsonAsync($"/api/admin/mail-sources/{id}")).GetProperty("testMessage").GetString(), StringComparison.Ordinal);

        var start = await admin.Client.PostJsonAsync($"/api/admin/mail-sources/{id}/google/connect");
        var url = new Uri(start.GetProperty("url").GetString()!);
        var q = QueryHelpers.ParseQuery(url.Query);
        Assert.Equal(GoogleTokenProvider.ReadOnlyScope, q["scope"].ToString());
        Assert.Equal("S256", q["code_challenge_method"].ToString());
        Assert.Equal("offline", q["access_type"].ToString());
        Assert.Equal(FakeGmail.ClientId, q["client_id"].ToString());
        var state = q["state"].ToString();

        // A pasted address with another state is refused.
        var forged = await admin.Client.PostAsync($"/api/admin/mail-sources/{id}/google/complete", new { returnUrl = $"http://127.0.0.1/?state=forged&code={FakeGmail.GoodCode}" });
        Assert.Equal("invalid_state", await TestClient.ProblemCodeAsync(forged));

        var done = await admin.Client.PostAsync($"/api/admin/mail-sources/{id}/google/complete",
            new { returnUrl = $"http://127.0.0.1/?state={Uri.EscapeDataString(state)}&code={FakeGmail.GoodCode}&scope={Uri.EscapeDataString(GoogleTokenProvider.ReadOnlyScope)}" });
        await TestClient.EnsureAsync(done, HttpStatusCode.Accepted);
        await RunTestsAsync();
        var tested = await admin.Client.GetJsonAsync($"/api/admin/mail-sources/{id}");
        Assert.True(tested.GetProperty("testStatus").GetString() == "Succeeded", tested.GetProperty("testMessage").GetString());
        Assert.StartsWith("Google account connected", tested.GetProperty("credentialSummary").GetString(), StringComparison.Ordinal);
        var source = await SourceAsync(org, id);
        Assert.Null(source.AuthPendingEncrypted); // the single-use code is gone
        Assert.Null(source.AuthStateHash);

        // The same address cannot be used twice.
        var replay = await admin.Client.PostAsync($"/api/admin/mail-sources/{id}/google/complete",
            new { returnUrl = $"http://127.0.0.1/?state={Uri.EscapeDataString(state)}&code={FakeGmail.GoodCode}" });
        Assert.Equal("invalid_state", await TestClient.ProblemCodeAsync(replay));

        // The refresh token keeps working: enable and sync.
        _gmail.Add("CV", Now, files: [new("cv.pdf", "application/pdf", Pdf)]);
        await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/admin/mail-sources/{id}/enable"), HttpStatusCode.OK);
        await SyncAllAsync(org, id);
        Assert.Single(await MessagesAsync(org, id));
        Assert.Contains(_gmail.Requests, r => r.Path == "/token");

        // Sync now: due at once, and a second pass stores nothing twice.
        await _api.InScopeAsync(sp =>
        {
            sp.GetRequiredService<ITenantContext>().SetTenant(org);
            return sp.GetRequiredService<AppDbContext>().MailSources.Where(s => s.Id == id).ExecuteUpdateAsync(u => u.SetProperty(s => s.NextSyncAt, DateTimeOffset.UtcNow.AddHours(1)));
        });
        await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/admin/mail-sources/{id}/sync-now"), HttpStatusCode.OK);
        Assert.True((await SourceAsync(org, id)).NextSyncAt <= DateTimeOffset.UtcNow);
        await SyncAllAsync(org, id);
        Assert.Single(await MessagesAsync(org, id));
        await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/admin/mail-sources/{id}/disable"), HttpStatusCode.OK);
        Assert.Equal("source_disabled", await TestClient.ProblemCodeAsync(await admin.Client.PostAsync($"/api/admin/mail-sources/{id}/sync-now")));
        Assert.All(_gmail.GmailMethods(), m => Assert.Equal("GET", m));
    }

    [Fact]
    public async Task A_consent_with_more_than_read_only_access_or_another_account_fails_the_test()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await AdminAsync(org);
        var id = (await admin.Client.PostJsonAsync("/api/admin/mail-sources", OAuthBody())).GetProperty("id").GetGuid();

        async Task<JsonElement> ConsentAsync(string code)
        {
            var start = await admin.Client.PostJsonAsync($"/api/admin/mail-sources/{id}/google/connect");
            var state = QueryHelpers.ParseQuery(new Uri(start.GetProperty("url").GetString()!).Query)["state"].ToString();
            await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/admin/mail-sources/{id}/google/complete",
                new { returnUrl = $"http://127.0.0.1/?state={Uri.EscapeDataString(state)}&code={code}" }), HttpStatusCode.Accepted);
            await RunTestsAsync();
            return await admin.Client.GetJsonAsync($"/api/admin/mail-sources/{id}");
        }

        var broad = await ConsentAsync(FakeGmail.BroadCode);
        Assert.Equal("Failed", broad.GetProperty("testStatus").GetString());
        Assert.Contains("more than read-only", broad.GetProperty("testMessage").GetString(), StringComparison.Ordinal);
        // The refused token is dropped, never stored (review A-L2).
        Assert.Contains("not connected", broad.GetProperty("credentialSummary").GetString(), StringComparison.Ordinal);

        // A token that does not say what it grants cannot be checked, so it is refused too (review A-L1).
        var unknown = await ConsentAsync(FakeGmail.NoScopeCode);
        Assert.Equal("Failed", unknown.GetProperty("testStatus").GetString());
        Assert.Contains("scopes not reported", unknown.GetProperty("testMessage").GetString(), StringComparison.Ordinal);
        Assert.Equal("test_required", await TestClient.ProblemCodeAsync(await admin.Client.PostAsync($"/api/admin/mail-sources/{id}/enable")));

        _gmail.ConsentedAccount = "someone.else@example.test";
        var wrong = await ConsentAsync(FakeGmail.GoodCode);
        Assert.Equal("Failed", wrong.GetProperty("testStatus").GetString());
        Assert.Contains("not this source's mailbox", wrong.GetProperty("testMessage").GetString(), StringComparison.Ordinal);
        Assert.Contains("not connected", wrong.GetProperty("credentialSummary").GetString(), StringComparison.Ordinal);

        // A test while a consent is still open leaves it alone (review A-L3), and an expired consent is refused.
        _gmail.ConsentedAccount = FakeGmail.Mailbox;
        var open = await admin.Client.PostJsonAsync($"/api/admin/mail-sources/{id}/google/connect");
        var openState = QueryHelpers.ParseQuery(new Uri(open.GetProperty("url").GetString()!).Query)["state"].ToString();
        await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/admin/mail-sources/{id}/test"), HttpStatusCode.Accepted);
        await RunTestsAsync();
        Assert.NotNull((await SourceAsync(org, id)).AuthPendingEncrypted);
        await _api.InScopeAsync(async sp =>
        {
            sp.GetRequiredService<ITenantContext>().SetTenant(org);
            return await sp.GetRequiredService<AppDbContext>().MailSources.Where(x => x.Id == id)
                .ExecuteUpdateAsync(u => u.SetProperty(x => x.AuthStateExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
        });
        var expired = await admin.Client.PostAsync($"/api/admin/mail-sources/{id}/google/complete",
            new { returnUrl = $"http://127.0.0.1/?state={Uri.EscapeDataString(openState)}&code={FakeGmail.GoodCode}" });
        Assert.Equal("invalid_state", await TestClient.ProblemCodeAsync(expired));

        // A cancelled consent says so and leaves nothing pending.
        var start = await admin.Client.PostJsonAsync($"/api/admin/mail-sources/{id}/google/connect");
        var state = QueryHelpers.ParseQuery(new Uri(start.GetProperty("url").GetString()!).Query)["state"].ToString();
        var cancelled = await admin.Client.PostAsync($"/api/admin/mail-sources/{id}/google/complete",
            new { returnUrl = $"http://127.0.0.1/?state={Uri.EscapeDataString(state)}&error=access_denied" });
        Assert.Equal("consent_failed", await TestClient.ProblemCodeAsync(cancelled));
        Assert.Null((await SourceAsync(org, id)).AuthPendingEncrypted);
    }

    [Fact]
    public async Task Only_the_admin_who_started_a_consent_can_finish_it()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await AdminAsync(org);
        var other = await AdminAsync(org);
        var id = (await admin.Client.PostJsonAsync("/api/admin/mail-sources", OAuthBody())).GetProperty("id").GetGuid();
        var start = await admin.Client.PostJsonAsync($"/api/admin/mail-sources/{id}/google/connect");
        var state = QueryHelpers.ParseQuery(new Uri(start.GetProperty("url").GetString()!).Query)["state"].ToString();
        var stolen = await other.Client.PostAsync($"/api/admin/mail-sources/{id}/google/complete",
            new { returnUrl = $"http://127.0.0.1/?state={Uri.EscapeDataString(state)}&code={FakeGmail.GoodCode}" });
        Assert.Equal("invalid_state", await TestClient.ProblemCodeAsync(stolen));
    }
}
