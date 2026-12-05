using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.IntegrationTests;

/// <summary>
/// Phase 12 passkeys (ADR 0021) with a software authenticator: registration behind step-up, passwordless sign-in,
/// a passkey as the second step after the password, origin binding, single-use challenges, removal.
/// </summary>
[Collection(PostgresGroup.Name)]
public sealed class PasskeyTests(PostgresFixture pg) : IDisposable
{
    private const string Origin = "https://talent.test"; // TestApi's PUBLIC_URL
    private readonly TestApi _api = new(pg);

    public void Dispose() => _api.Dispose();

    private static async Task StepUpAsync(SignedInUser u) =>
        await TestClient.EnsureAsync(await u.Client.PostAsync("/api/auth/step-up", new { password = TestApi.Password, code = TestApi.CurrentCode(u.Secret) }), HttpStatusCode.OK);

    private static async Task<JsonElement> RegisterAsync(SignedInUser u, SoftAuthenticator authenticator, string name = "Laptop")
    {
        var options = await u.Client.PostJsonAsync("/api/account/passkeys/options");
        var resp = await u.Client.PostAsync("/api/account/passkeys", new { credential = authenticator.Create(options), name });
        await TestClient.EnsureAsync(resp, HttpStatusCode.Created);
        return await resp.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<HttpResponseMessage> PasswordlessAsync(TestClient client, SoftAuthenticator authenticator)
    {
        var options = await client.PostJsonAsync("/api/auth/passkey/options");
        return await client.PostAsync("/api/auth/passkey", new { credential = authenticator.Get(options) });
    }

    [Fact]
    public async Task A_user_registers_a_passkey_behind_step_up_and_signs_in_with_it_alone()
    {
        var org = await _api.CreateOrgAsync();
        var user = await _api.CreateUserAsync(org, Roles.Recruiter);
        var authenticator = new SoftAuthenticator(Origin);

        // Adding a way to sign in needs a fresh confirmation.
        Assert.Equal("step_up_required", await TestClient.ProblemCodeAsync(await user.Client.PostAsync("/api/account/passkeys/options")));
        await StepUpAsync(user);
        var options = await user.Client.PostJsonAsync("/api/account/passkeys/options");
        Assert.Equal("talent.test", options.GetProperty("rp").GetProperty("id").GetString());
        Assert.Equal("required", options.GetProperty("authenticatorSelection").GetProperty("userVerification").GetString());
        var created = await RegisterAsync(user, authenticator, "Work laptop");
        Assert.Equal("Work laptop", created.GetProperty("name").GetString());

        var list = await user.Client.GetJsonAsync("/api/account/passkeys");
        Assert.Equal("Work laptop", Assert.Single(list.EnumerateArray()).GetProperty("name").GetString());
        Assert.NotNull(await _api.LatestEmailAsync(user.Email, "passkey_added"));

        // Passwordless: a new device signs in with the passkey alone.
        var device = _api.Client();
        var signedIn = await PasswordlessAsync(device, authenticator);
        await TestClient.EnsureAsync(signedIn, HttpStatusCode.OK);
        Assert.Equal("SignedIn", (await signedIn.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
        Assert.Equal(user.Id, (await device.GetJsonAsync("/api/auth/me")).GetProperty("id").GetGuid());
        var audits = await _api.InScopeAsync(sp => sp.GetRequiredService<AppDbContext>().AuditLog.AsNoTracking()
            .Where(a => a.UserId == user.Id && a.Action == AuditActions.LoginSucceeded).Select(a => a.DetailsJson).ToListAsync());
        Assert.Contains(audits, d => d != null && d.Contains("passkey", StringComparison.Ordinal));

        // Rename keeps working without step-up; the server never returns key material.
        var id = created.GetProperty("id").GetString()!;
        await TestClient.EnsureAsync(await user.Client.PutAsync($"/api/account/passkeys/{id}", new { name = "Phone" }), HttpStatusCode.OK);
        var raw = (await user.Client.GetJsonAsync("/api/account/passkeys")).GetRawText();
        Assert.Contains("Phone", raw, StringComparison.Ordinal);
        Assert.DoesNotContain("publicKey", raw, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Passkey_sign_in_fails_from_another_origin_on_replay_and_for_a_deactivated_account()
    {
        var org = await _api.CreateOrgAsync();
        var user = await _api.CreateUserAsync(org, Roles.Recruiter);
        var authenticator = new SoftAuthenticator(Origin);
        await StepUpAsync(user);
        await RegisterAsync(user, authenticator);

        // A look-alike site cannot use the passkey's answer.
        authenticator.Origin = "https://talent.test.evil.example";
        var phished = await PasswordlessAsync(_api.Client(), authenticator);
        Assert.Equal(HttpStatusCode.Unauthorized, phished.StatusCode);
        authenticator.Origin = Origin;

        // The challenge is single use: the same answer twice does not sign in twice.
        var client = _api.Client();
        var options = await client.PostJsonAsync("/api/auth/passkey/options");
        var answer = authenticator.Get(options);
        await TestClient.EnsureAsync(await client.PostAsync("/api/auth/passkey", new { credential = answer }), HttpStatusCode.OK);
        var other = _api.Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.PostAsync("/api/auth/passkey", new { credential = answer })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/auth/passkey", new { credential = answer })).StatusCode);

        // A deactivated account cannot sign in with its passkey.
        await _api.InScopeAsync(sp => sp.GetRequiredService<AppDbContext>().Users.Where(u => u.Id == user.Id)
            .ExecuteUpdateAsync(u => u.SetProperty(x => x.IsActive, false)));
        Assert.Equal(HttpStatusCode.Unauthorized, (await PasswordlessAsync(_api.Client(), authenticator)).StatusCode);
    }

    [Fact]
    public async Task A_passkey_can_be_the_second_step_but_only_the_users_own()
    {
        var org = await _api.CreateOrgAsync();
        var alice = await _api.CreateUserAsync(org, Roles.Recruiter);
        var bob = await _api.CreateUserAsync(org, Roles.Recruiter);
        var aliceKey = new SoftAuthenticator(Origin);
        var bobKey = new SoftAuthenticator(Origin);
        await StepUpAsync(alice);
        await RegisterAsync(alice, aliceKey);
        await StepUpAsync(bob);
        await RegisterAsync(bob, bobKey);

        async Task<(TestClient Client, JsonElement Options)> PasswordStepAsync(string email)
        {
            var c = _api.Client();
            var login = await c.PostAsync("/api/auth/login", new { email, password = TestApi.Password });
            await TestClient.EnsureAsync(login, HttpStatusCode.OK);
            Assert.Equal("TwoFactorRequired", (await login.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
            return (c, await c.PostJsonAsync("/api/auth/login/2fa/passkey/options"));
        }

        // Bob's passkey does not finish Alice's sign-in.
        var (c1, o1) = await PasswordStepAsync(alice.Email);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c1.PostAsync("/api/auth/login/2fa/passkey", new { credential = bobKey.Get(o1, which: 0) })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c1.GetAsync("/api/auth/me")).StatusCode);

        // Alice's does.
        var (c2, o2) = await PasswordStepAsync(alice.Email);
        var done = await c2.PostAsync("/api/auth/login/2fa/passkey", new { credential = aliceKey.Get(o2) });
        await TestClient.EnsureAsync(done, HttpStatusCode.OK);
        Assert.Equal(alice.Id, (await c2.GetJsonAsync("/api/auth/me")).GetProperty("id").GetGuid());

        // Without the password step there is nothing to finish.
        Assert.Equal(HttpStatusCode.Unauthorized, (await _api.Client().PostAsync("/api/auth/login/2fa/passkey/options")).StatusCode);
    }

    [Fact]
    public async Task A_removed_passkey_no_longer_signs_in_and_removal_needs_step_up()
    {
        var org = await _api.CreateOrgAsync();
        var user = await _api.CreateUserAsync(org, Roles.Admin);
        var other = await _api.CreateUserAsync(org, Roles.Admin);
        var authenticator = new SoftAuthenticator(Origin);
        await StepUpAsync(user);
        var id = (await RegisterAsync(user, authenticator)).GetProperty("id").GetString()!;

        // Only the owner can see or remove it.
        Assert.Empty((await other.Client.GetJsonAsync("/api/account/passkeys")).EnumerateArray());
        await StepUpAsync(other);
        Assert.Equal(HttpStatusCode.NotFound, (await other.Client.DeleteAsync($"/api/account/passkeys/{id}")).StatusCode);

        var fresh = await _api.SignInAsync(user.Email, user.Secret); // a session without a recent step-up
        Assert.Equal("step_up_required", await TestClient.ProblemCodeAsync(await fresh.DeleteAsync($"/api/account/passkeys/{id}")));
        await TestClient.EnsureAsync(await user.Client.DeleteAsync($"/api/account/passkeys/{id}"), HttpStatusCode.NoContent);
        Assert.NotNull(await _api.LatestEmailAsync(user.Email, "passkey_removed"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await PasswordlessAsync(_api.Client(), authenticator)).StatusCode);
    }

    [Fact]
    public async Task This_wasnt_me_removes_every_passkey_and_each_notice_keeps_its_own_lock_link()
    {
        var org = await _api.CreateOrgAsync();
        var user = await _api.CreateUserAsync(org, Roles.Recruiter);
        var mine = new SoftAuthenticator(Origin);
        var intruder = new SoftAuthenticator(Origin);
        await StepUpAsync(user);
        await RegisterAsync(user, mine, "Mine");
        await RegisterAsync(user, intruder, "Intruder");
        // Later changes (here another add and a removal) must not cancel the link in the first "added" email (review L2).
        var throwaway = (await RegisterAsync(user, new SoftAuthenticator(Origin), "Throwaway")).GetProperty("id").GetString()!;
        await TestClient.EnsureAsync(await user.Client.DeleteAsync($"/api/account/passkeys/{throwaway}"), HttpStatusCode.NoContent);

        // Renames are audited; names with invisible characters are refused (review L3).
        var id = (await user.Client.GetJsonAsync("/api/account/passkeys")).EnumerateArray().First().GetProperty("id").GetString()!;
        Assert.Equal(HttpStatusCode.BadRequest, (await user.Client.PutAsync($"/api/account/passkeys/{id}", new { name = "IT\u202Eevil" })).StatusCode);
        await TestClient.EnsureAsync(await user.Client.PutAsync($"/api/account/passkeys/{id}", new { name = "Mine, renamed" }), HttpStatusCode.OK);
        Assert.True(await _api.InScopeAsync(sp => sp.GetRequiredService<AppDbContext>().AuditLog.AsNoTracking()
            .AnyAsync(a => a.UserId == user.Id && a.Action == AuditActions.PasskeyRenamed)));

        var firstNotice = await _api.InScopeAsync(sp => sp.GetRequiredService<AppDbContext>().SystemEmails.AsNoTracking()
            .Where(e => e.ToAddress == user.Email && e.Kind == "passkey_added").OrderBy(e => e.CreatedAt).FirstAsync());
        var link = TestApi.LinkFragment(firstNotice);
        await TestClient.EnsureAsync(await _api.Client().PostAsync("/api/auth/lock", new { userId = Guid.Parse(link["uid"]), token = link["token"] }), HttpStatusCode.NoContent);

        // The intruder's passkey does not outlive the lock (review M1), and neither does the user's own.
        Assert.Equal(0, await _api.InScopeAsync(sp => sp.GetRequiredService<AppDbContext>()
            .Set<Microsoft.AspNetCore.Identity.IdentityUserPasskey<Guid>>().CountAsync(p => p.UserId == user.Id)));
        Assert.Equal(HttpStatusCode.Unauthorized, (await PasswordlessAsync(_api.Client(), intruder)).StatusCode);
    }

    [Fact]
    public async Task An_admin_2fa_reset_removes_the_users_passkeys()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var user = await _api.CreateUserAsync(org, Roles.Recruiter);
        var authenticator = new SoftAuthenticator(Origin);
        await StepUpAsync(user);
        await RegisterAsync(user, authenticator);

        await StepUpAsync(admin);
        await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/admin/users/{user.Id}/reset-2fa"), HttpStatusCode.NoContent);
        Assert.Equal(0, await _api.InScopeAsync(sp => sp.GetRequiredService<AppDbContext>()
            .Set<Microsoft.AspNetCore.Identity.IdentityUserPasskey<Guid>>().CountAsync(p => p.UserId == user.Id)));
        Assert.Equal(HttpStatusCode.Unauthorized, (await PasswordlessAsync(_api.Client(), authenticator)).StatusCode);
    }
}
