using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.IntegrationTests;

[Collection(PostgresGroup.Name)]
public sealed class AdminTests(PostgresFixture pg) : IDisposable
{
    private readonly TestApi _api = new(pg);

    private static async Task StepUpAsync(SignedInUser u) =>
        await TestClient.EnsureAsync(await u.Client.PostAsync("/api/auth/step-up", new { password = TestApi.Password, code = TestApi.CurrentCode(u.Secret) }), HttpStatusCode.OK);

    [Fact]
    public async Task Admin_invites_by_email_and_the_invitee_can_join()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var email = $"inv-{Guid.NewGuid():N}@example.test";
        await TestClient.EnsureAsync(await admin.Client.PostAsync("/api/admin/invites", new { email, role = Roles.HiringManager, displayName = "Hiring Manager" }), HttpStatusCode.OK);
        Assert.Equal(1, (await admin.Client.GetJsonAsync("/api/admin/invites")).EnumerateArray().Count(i => i.GetProperty("email").GetString() == email));

        var mail = await _api.LatestEmailAsync(email, "invite");
        Assert.NotNull(mail);
        Assert.StartsWith("https://talent.test/accept-invite#token=", mail.TextBody!.Split('\n').Single(l => l.StartsWith("https://", StringComparison.Ordinal)), StringComparison.Ordinal);
        var token = TestApi.LinkFragment(mail)["token"];
        using var invitee = _api.Client();
        await TestClient.EnsureAsync(await invitee.PostAsync("/api/auth/invites/accept", new { token, password = TestApi.Password }), HttpStatusCode.OK);
        Assert.Equal(Roles.HiringManager, (await invitee.GetJsonAsync("/api/auth/me")).GetProperty("role").GetString());

        // A second invite for an existing user is refused.
        var dup = await admin.Client.PostAsync("/api/admin/invites", new { email, role = Roles.Recruiter });
        Assert.Equal(HttpStatusCode.BadRequest, dup.StatusCode);
    }

    [Fact]
    public async Task Revoked_invites_cannot_be_used()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var email = $"rev-{Guid.NewGuid():N}@example.test";
        var created = await admin.Client.PostJsonAsync("/api/admin/invites", new { email, role = Roles.Recruiter });
        var token = TestApi.LinkFragment((await _api.LatestEmailAsync(email, "invite"))!)["token"];
        await TestClient.EnsureAsync(await admin.Client.DeleteAsync($"/api/admin/invites/{created.GetProperty("id").GetGuid()}"), HttpStatusCode.NoContent);
        using var c = _api.Client();
        Assert.Equal(HttpStatusCode.NotFound, (await c.PostAsync("/api/auth/invites/accept", new { token, password = TestApi.Password })).StatusCode);
    }

    [Fact]
    public async Task Deactivating_a_user_ends_their_sessions_and_blocks_login()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var user = await _api.CreateUserAsync(org, Roles.Recruiter);
        await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/admin/users/{user.Id}/deactivate"), HttpStatusCode.NoContent);
        Assert.Equal(HttpStatusCode.Unauthorized, (await user.Client.GetAsync("/api/account")).StatusCode);
        using var c = _api.Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.PostAsync("/api/auth/login", new { email = user.Email, password = TestApi.Password })).StatusCode);
    }

    [Fact]
    public async Task The_last_active_admin_cannot_be_demoted_or_deactivated()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var demote = await admin.Client.PutAsync($"/api/admin/users/{admin.Id}/role", new { role = Roles.Recruiter });
        Assert.Equal(HttpStatusCode.Conflict, demote.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.Client.PostAsync($"/api/admin/users/{admin.Id}/deactivate")).StatusCode);
    }

    [Fact]
    public async Task Role_change_applies_immediately_and_is_audited()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var user = await _api.CreateUserAsync(org, Roles.Recruiter);
        await StepUpAsync(admin);
        await TestClient.EnsureAsync(await admin.Client.PutAsync($"/api/admin/users/{user.Id}/role", new { role = Roles.Admin }), HttpStatusCode.NoContent);
        Assert.Equal(HttpStatusCode.Unauthorized, (await user.Client.GetAsync("/api/account")).StatusCode); // re-login picks up the role
        using var again = await _api.SignInAsync(user.Email, user.Secret);
        Assert.Equal(HttpStatusCode.OK, (await again.GetAsync("/api/admin/users")).StatusCode);
        var audit = await admin.Client.GetJsonAsync("/api/admin/audit?action=user.role");
        Assert.Contains(audit.GetProperty("items").EnumerateArray(), a => a.GetProperty("entityId").GetString() == user.Id.ToString());
    }

    [Fact]
    public async Task Admin_2fa_reset_needs_step_up_and_sends_a_setup_link()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var user = await _api.CreateUserAsync(org, Roles.Recruiter);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.Client.PostAsync($"/api/admin/users/{user.Id}/reset-2fa")).StatusCode);
        await StepUpAsync(admin);
        await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/admin/users/{user.Id}/reset-2fa"), HttpStatusCode.NoContent);
        Assert.Equal(HttpStatusCode.Unauthorized, (await user.Client.GetAsync("/api/account")).StatusCode);

        // The old password alone no longer opens the account (review M3).
        using var c = _api.Client();
        var login = await c.PostAsync("/api/auth/login", new { email = user.Email, password = TestApi.Password });
        Assert.Equal(HttpStatusCode.Forbidden, login.StatusCode);
        Assert.Equal("setup_link_required", await TestClient.ProblemCodeAsync(login));

        // The emailed setup link: new password, then a new authenticator.
        var token = TestApi.LinkFragment((await _api.LatestEmailAsync(user.Email, "2fa_reset"))!)["token"];
        Assert.True((await c.PostJsonAsync("/api/auth/invites/inspect", new { token })).GetProperty("accountSetup").GetBoolean());
        const string newPassword = "Harbor-Willow-Signal-81";
        var accept = await c.PostJsonAsync("/api/auth/invites/accept", new { token, password = newPassword });
        Assert.Equal("EnrolmentRequired", accept.GetProperty("status").GetString());
        var setup = await c.PostJsonAsync("/api/auth/enrol/start");
        var secret = setup.GetProperty("secret").GetString()!;
        await TestClient.EnsureAsync(await c.PostAsync("/api/auth/enrol/confirm", new { code = TestApi.CurrentCode(secret) }), HttpStatusCode.OK);
        Assert.Equal(Roles.Recruiter, (await c.GetJsonAsync("/api/auth/me")).GetProperty("role").GetString());
        using var again = await _api.SignInAsync(user.Email, secret, newPassword);
        using var reuse = _api.Client();
        Assert.Equal(HttpStatusCode.NotFound, (await reuse.PostAsync("/api/auth/invites/accept", new { token, password = "Other-Phrase-Long-123" })).StatusCode);
    }

    [Fact]
    public async Task Granting_admin_needs_step_up()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var user = await _api.CreateUserAsync(org, Roles.Recruiter);
        var invite = await admin.Client.PostAsync("/api/admin/invites", new { email = $"a-{Guid.NewGuid():N}@example.test", role = Roles.Admin });
        Assert.Equal(HttpStatusCode.Forbidden, invite.StatusCode);
        Assert.Equal("step_up_required", await TestClient.ProblemCodeAsync(invite));
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.Client.PutAsync($"/api/admin/users/{user.Id}/role", new { role = Roles.Admin })).StatusCode);
        await StepUpAsync(admin);
        await TestClient.EnsureAsync(await admin.Client.PutAsync($"/api/admin/users/{user.Id}/role", new { role = Roles.Admin }), HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task Admins_only_see_and_touch_their_own_organization()
    {
        var orgA = await _api.CreateOrgAsync();
        var orgB = await _api.CreateOrgAsync();
        var adminA = await _api.CreateUserAsync(orgA, Roles.Admin);
        var userB = await _api.CreateUserAsync(orgB, Roles.Recruiter);

        var users = await adminA.Client.GetJsonAsync("/api/admin/users");
        Assert.DoesNotContain(users.EnumerateArray(), u => u.GetProperty("id").GetGuid() == userB.Id);
        Assert.Equal(HttpStatusCode.NotFound, (await adminA.Client.PostAsync($"/api/admin/users/{userB.Id}/deactivate")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await adminA.Client.PutAsync($"/api/admin/users/{userB.Id}/role", new { role = Roles.HiringManager })).StatusCode);
        var audit = await adminA.Client.GetJsonAsync("/api/admin/audit?limit=200");
        Assert.DoesNotContain(audit.GetProperty("items").EnumerateArray(), a => a.GetProperty("userId").ValueKind != JsonValueKind.Null && a.GetProperty("userId").GetGuid() == userB.Id);
        Assert.Equal(orgA, (await adminA.Client.GetJsonAsync("/api/admin/organization")).GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Organization_settings_are_validated_saved_and_audited()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var current = await admin.Client.GetJsonAsync("/api/admin/organization");
        var settings = JsonSerializer.Deserialize<Dictionary<string, object?>>(current.GetProperty("settings").GetRawText())!;

        settings["jobCodePrefix"] = "job1";
        var bad = await admin.Client.PutAsync("/api/admin/organization", new { name = "Renamed", settings });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        settings["jobCodePrefix"] = "HR";
        settings["careersEmail"] = "careers@example.test";
        settings["branding"] = new { displayName = "Renamed Co", primaryColor = "#123ABC" };
        await TestClient.EnsureAsync(await admin.Client.PutAsync("/api/admin/organization", new { name = "Renamed", settings }), HttpStatusCode.NoContent);
        var saved = await admin.Client.GetJsonAsync("/api/admin/organization");
        Assert.Equal("HR", saved.GetProperty("settings").GetProperty("jobCodePrefix").GetString());
        Assert.Equal("#123ABC", saved.GetProperty("settings").GetProperty("branding").GetProperty("primaryColor").GetString());
        Assert.Equal("Renamed Co", (await admin.Client.GetJsonAsync("/api/auth/me")).GetProperty("organization").GetProperty("displayName").GetString());
        var audit = await admin.Client.GetJsonAsync("/api/admin/audit?action=org.settings");
        Assert.NotEqual(0, audit.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public async Task Audit_export_is_csv_with_formula_injection_neutralised()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        await _api.InScopeAsync(async sp =>
        {
            var db = sp.GetRequiredService<AppDbContext>();
            db.AuditLog.Add(new AuditEntry { Id = Guid.CreateVersion7(), OrgId = org, Action = "test.injection", EntityType = "=HYPERLINK(\"x\")", At = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            return 0;
        });
        var resp = await admin.Client.GetAsync("/api/admin/audit/export?action=test.");
        await TestClient.EnsureAsync(resp, HttpStatusCode.OK);
        Assert.Equal("text/csv", resp.Content.Headers.ContentType?.MediaType);
        var csv = await resp.Content.ReadAsStringAsync();
        Assert.Contains("\"'=HYPERLINK(\"\"x\"\")\"", csv, StringComparison.Ordinal);
    }

    public void Dispose() => _api.Dispose();
}
