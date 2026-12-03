using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.IntegrationTests;

/// <summary>Phase 1 acceptance (doc 10) and doc 06 rules, through the real HTTP pipeline.</summary>
[Collection(PostgresGroup.Name)]
public sealed class AuthFlowTests(PostgresFixture pg) : IDisposable
{
    private readonly TestApi _api = new(pg);

    [Fact]
    public async Task Invite_password_enrolment_login_email_change_and_logout_others()
    {
        var org = await _api.CreateOrgAsync();
        var email = $"flow-{Guid.NewGuid():N}@example.test";
        var token = await _api.InviteAsync(org, email, Roles.Recruiter);
        using var device1 = _api.Client();

        // Invite: inspect, then a common password is refused, then a good one works.
        var info = await device1.PostJsonAsync("/api/auth/invites/inspect", new { token });
        Assert.Equal(email, info.GetProperty("email").GetString());
        var weak = await device1.PostAsync("/api/auth/invites/accept", new { token, password = "password1234" });
        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        var accept = await device1.PostAsync("/api/auth/invites/accept", new { token, password = TestApi.Password });
        await TestClient.EnsureAsync(accept, HttpStatusCode.OK);
        Assert.Equal("EnrolmentRequired", (await accept.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());

        // Until enrolment, everything except /me, logout and enrolment is refused.
        var blocked = await device1.GetAsync("/api/account");
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
        Assert.Equal("mfa_enrolment_required", await TestClient.ProblemCodeAsync(blocked));
        Assert.False((await device1.GetJsonAsync("/api/auth/me")).GetProperty("mfaEnrolled").GetBoolean());

        // The invite is single-use.
        var reuse = await _api.Client().PostAsync("/api/auth/invites/accept", new { token, password = TestApi.Password });
        Assert.Equal(HttpStatusCode.NotFound, reuse.StatusCode);

        // Enrol: wrong code refused, right code gives 10 recovery codes.
        var setup = await device1.PostJsonAsync("/api/auth/enrol/start");
        var secret = setup.GetProperty("secret").GetString()!;
        Assert.StartsWith("data:image/svg+xml;base64,", setup.GetProperty("qrCodeDataUrl").GetString(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, (await device1.PostAsync("/api/auth/enrol/confirm", new { code = TestApi.WrongCode(secret) })).StatusCode);
        var enrolled = await device1.PostJsonAsync("/api/auth/enrol/confirm", new { code = TestApi.CurrentCode(secret) });
        Assert.Equal(10, enrolled.GetProperty("recoveryCodes").GetArrayLength());
        Assert.Equal(HttpStatusCode.OK, (await device1.GetAsync("/api/account")).StatusCode);

        // Login on a second device needs the second factor.
        using var device2 = await _api.SignInAsync(email, secret);
        Assert.Equal(HttpStatusCode.OK, (await device2.GetAsync("/api/account")).StatusCode);

        // Email change: step-up required, then a link to the new address and a lock link to the old one.
        var newEmail = $"new-{Guid.NewGuid():N}@example.test";
        var noStepUp = await device1.PostAsync("/api/account/email", new { newEmail });
        Assert.Equal(HttpStatusCode.Forbidden, noStepUp.StatusCode);
        Assert.Equal("step_up_required", await TestClient.ProblemCodeAsync(noStepUp));
        await TestClient.EnsureAsync(await device1.PostAsync("/api/auth/step-up", new { password = TestApi.Password, code = TestApi.CurrentCode(secret) }), HttpStatusCode.OK);
        await TestClient.EnsureAsync(await device1.PostAsync("/api/account/email", new { newEmail }), HttpStatusCode.Accepted);
        Assert.NotNull(await _api.LatestEmailAsync(email, "email_change_notice"));
        var confirmMail = await _api.LatestEmailAsync(newEmail, "email_change_confirm");
        Assert.NotNull(confirmMail);
        var link = TestApi.LinkFragment(confirmMail);

        // Nothing changes before confirmation.
        Assert.Equal(email, (await device1.GetJsonAsync("/api/auth/me")).GetProperty("email").GetString());
        await TestClient.EnsureAsync(await device1.PostAsync("/api/auth/email/confirm",
            new { userId = Guid.Parse(link["uid"]), newEmail = link["email"], token = link["token"] }), HttpStatusCode.NoContent);

        // The confirming browser stays signed in; the other device's session ended.
        Assert.Equal(newEmail, (await device1.GetJsonAsync("/api/auth/me")).GetProperty("email").GetString());
        Assert.Equal(HttpStatusCode.Unauthorized, (await device2.GetAsync("/api/account")).StatusCode);

        // Sign in with the new address on a third device, then "sign out all other sessions" from device 1.
        using var device3 = await _api.SignInAsync(newEmail, secret);
        var sessions = await device1.GetJsonAsync("/api/account/sessions");
        Assert.Equal(2, sessions.GetArrayLength());
        var revoked = await device1.PostJsonAsync("/api/account/sessions/revoke-others");
        Assert.Equal(1, revoked.GetProperty("count").GetInt32());
        Assert.Equal(HttpStatusCode.Unauthorized, (await device3.GetAsync("/api/account")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await device1.GetAsync("/api/account")).StatusCode);

        // Audit rows exist for the whole story.
        var actions = await AuditActionsAsync(org);
        foreach (var expected in new[] { AuditActions.InviteCreated, AuditActions.InviteAccepted, AuditActions.TwoFactorEnrolled,
                     AuditActions.TwoFactorSucceeded, AuditActions.StepUpSucceeded, AuditActions.EmailChangeRequested,
                     AuditActions.EmailChanged, AuditActions.OtherSessionsRevoked })
            Assert.Contains(expected, actions);
    }

    [Fact]
    public async Task Five_wrong_passwords_lock_the_account_for_15_minutes()
    {
        var org = await _api.CreateOrgAsync();
        var user = await _api.CreateUserAsync(org, Roles.Recruiter);
        using var attacker = _api.Client();
        for (var i = 0; i < 4; i++)
        {
            var bad = await attacker.PostAsync("/api/auth/login", new { email = user.Email, password = "wrong-password-" + i });
            Assert.Equal(HttpStatusCode.Unauthorized, bad.StatusCode);
            Assert.Equal("invalid_credentials", await TestClient.ProblemCodeAsync(bad));
        }
        // The fifth failure locks the account; then even the right password gets the same generic answer.
        Assert.Equal(HttpStatusCode.Unauthorized, (await attacker.PostAsync("/api/auth/login", new { email = user.Email, password = "wrong-password-4" })).StatusCode);
        var locked = await attacker.PostAsync("/api/auth/login", new { email = user.Email, password = TestApi.Password });
        Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
        Assert.Equal("invalid_credentials", await TestClient.ProblemCodeAsync(locked));
        Assert.Contains(AuditActions.LoginLockedOut, await AuditActionsAsync(org));
        Assert.Contains(AuditActions.LoginFailed, await AuditActionsAsync(org));
    }

    [Fact]
    public async Task Wrong_totp_codes_count_toward_lockout()
    {
        var org = await _api.CreateOrgAsync();
        var user = await _api.CreateUserAsync(org, Roles.Recruiter);
        using var client = _api.Client();
        await TestClient.EnsureAsync(await client.PostAsync("/api/auth/login", new { email = user.Email, password = TestApi.Password }), HttpStatusCode.OK);
        HttpResponseMessage last = null!;
        for (var i = 0; i < 5; i++)
            last = await client.PostAsync("/api/auth/login/2fa", new { code = TestApi.WrongCode(user.Secret) });
        Assert.Equal(HttpStatusCode.Unauthorized, last.StatusCode);
        var right = await client.PostAsync("/api/auth/login/2fa", new { code = TestApi.CurrentCode(user.Secret) });
        Assert.NotEqual(HttpStatusCode.OK, right.StatusCode);
    }

    [Fact]
    public async Task Unknown_accounts_get_the_same_generic_answer()
    {
        using var client = _api.Client();
        var resp = await client.PostAsync("/api/auth/login", new { email = $"nobody-{Guid.NewGuid():N}@example.test", password = TestApi.Password });
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        Assert.Equal("invalid_credentials", await TestClient.ProblemCodeAsync(resp));
    }

    [Fact]
    public async Task Login_is_rate_limited_per_ip()
    {
        using var client = _api.Client();
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 11; i++)
            statuses.Add((await client.PostAsync("/api/auth/login", new { email = "rate@example.test", password = "x-wrong-password" })).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[^1]);
        Assert.DoesNotContain(HttpStatusCode.TooManyRequests, statuses.Take(10));
    }

    [Fact]
    public async Task Recovery_code_signs_in_once()
    {
        var org = await _api.CreateOrgAsync();
        var user = await _api.CreateUserAsync(org, Roles.Recruiter);
        var code = user.RecoveryCodes[0];
        using var a = _api.Client();
        await TestClient.EnsureAsync(await a.PostAsync("/api/auth/login", new { email = user.Email, password = TestApi.Password }), HttpStatusCode.OK);
        await TestClient.EnsureAsync(await a.PostAsync("/api/auth/login/2fa", new { recoveryCode = code }), HttpStatusCode.OK);
        using var b = _api.Client();
        await TestClient.EnsureAsync(await b.PostAsync("/api/auth/login", new { email = user.Email, password = TestApi.Password }), HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.Unauthorized, (await b.PostAsync("/api/auth/login/2fa", new { recoveryCode = code })).StatusCode);
        Assert.Contains(AuditActions.RecoveryCodeUsed, await AuditActionsAsync(org));
    }

    [Fact]
    public async Task Recovery_codes_are_stored_hashed_and_the_authenticator_key_encrypted()
    {
        var org = await _api.CreateOrgAsync();
        var user = await _api.CreateUserAsync(org, Roles.Recruiter);
        var tokens = await _api.InScopeAsync(sp => sp.GetRequiredService<AppDbContext>().UserTokens.AsNoTracking()
            .Where(t => t.UserId == user.Id).ToListAsync());
        var codes = tokens.Single(t => t.Name == "RecoveryCodes").Value!;
        Assert.DoesNotContain(user.RecoveryCodes[0], codes, StringComparison.OrdinalIgnoreCase);
        var key = tokens.Single(t => t.Name == "AuthenticatorKey").Value!;
        Assert.NotEqual(user.Secret.Replace(" ", "", StringComparison.Ordinal), key);
        Assert.DoesNotContain(user.Secret.Replace(" ", "", StringComparison.Ordinal), key, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Password_reset_needs_the_link_and_a_second_factor()
    {
        var org = await _api.CreateOrgAsync();
        var user = await _api.CreateUserAsync(org, Roles.Recruiter);
        using var client = _api.Client();
        await TestClient.EnsureAsync(await client.PostAsync("/api/auth/password/forgot", new { email = user.Email }), HttpStatusCode.Accepted);
        // Unknown addresses get the same answer.
        await TestClient.EnsureAsync(await client.PostAsync("/api/auth/password/forgot", new { email = "nobody@example.test" }), HttpStatusCode.Accepted);

        var link = TestApi.LinkFragment((await _api.LatestEmailAsync(user.Email, "password_reset"))!);
        const string newPassword = "Granite-Lantern-Orbit-93";
        var noCode = await client.PostAsync("/api/auth/password/reset", new { userId = Guid.Parse(link["uid"]), token = link["token"], password = newPassword });
        Assert.Equal(HttpStatusCode.Unauthorized, noCode.StatusCode);
        await TestClient.EnsureAsync(await client.PostAsync("/api/auth/password/reset",
            new { userId = Guid.Parse(link["uid"]), token = link["token"], password = newPassword, code = TestApi.CurrentCode(user.Secret) }), HttpStatusCode.NoContent);

        // Old sessions ended, the link is single-use, the new password works.
        Assert.Equal(HttpStatusCode.Unauthorized, (await user.Client.GetAsync("/api/account")).StatusCode);
        var again = await client.PostAsync("/api/auth/password/reset",
            new { userId = Guid.Parse(link["uid"]), token = link["token"], password = "Another-Pass-Phrase-11", code = TestApi.CurrentCode(user.Secret) });
        Assert.Equal(HttpStatusCode.BadRequest, again.StatusCode);
        using var signedIn = await _api.SignInAsync(user.Email, user.Secret, newPassword);
    }

    [Fact]
    public async Task Password_change_needs_step_up_ends_other_sessions_and_sends_a_lock_link_that_works()
    {
        var org = await _api.CreateOrgAsync();
        var user = await _api.CreateUserAsync(org, Roles.Recruiter);
        using var other = await _api.SignInAsync(user.Email, user.Secret);
        var c = user.Client;
        const string newPassword = "Velvet-Compass-Tundra-58";
        Assert.Equal(HttpStatusCode.Forbidden, (await c.PostAsync("/api/account/password", new { currentPassword = TestApi.Password, newPassword })).StatusCode);
        await TestClient.EnsureAsync(await c.PostAsync("/api/auth/step-up", new { password = TestApi.Password, code = TestApi.CurrentCode(user.Secret) }), HttpStatusCode.OK);
        await TestClient.EnsureAsync(await c.PostAsync("/api/account/password", new { currentPassword = TestApi.Password, newPassword }), HttpStatusCode.NoContent);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/account")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.GetAsync("/api/account")).StatusCode);

        // "This wasn't me": the lock link locks the account and ends every session.
        var lockLink = TestApi.LinkFragment((await _api.LatestEmailAsync(user.Email, "password_changed"))!);
        using var anon = _api.Client();
        await TestClient.EnsureAsync(await anon.PostAsync("/api/auth/lock", new { userId = Guid.Parse(lockLink["uid"]), token = lockLink["token"] }), HttpStatusCode.NoContent);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c.GetAsync("/api/account")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.PostAsync("/api/auth/login", new { email = user.Email, password = newPassword })).StatusCode);
        Assert.Contains(AuditActions.AccountLockedByUser, await AuditActionsAsync(org));
    }

    [Fact]
    public async Task Authenticator_reenrolment_replaces_the_key_only_after_a_valid_code()
    {
        var org = await _api.CreateOrgAsync();
        var user = await _api.CreateUserAsync(org, Roles.Recruiter);
        var c = user.Client;
        await TestClient.EnsureAsync(await c.PostAsync("/api/auth/step-up", new { password = TestApi.Password, code = TestApi.CurrentCode(user.Secret) }), HttpStatusCode.OK);
        var setup = await c.PostJsonAsync("/api/account/authenticator/start");
        var newSecret = setup.GetProperty("secret").GetString()!;
        Assert.Equal(HttpStatusCode.BadRequest, (await c.PostAsync("/api/account/authenticator/confirm", new { code = TestApi.WrongCode(newSecret) })).StatusCode);
        using (var stillOld = await _api.SignInAsync(user.Email, user.Secret)) { } // the old app still works

        var confirm = await c.PostJsonAsync("/api/account/authenticator/confirm", new { code = TestApi.CurrentCode(newSecret) });
        Assert.Equal(10, confirm.GetProperty("recoveryCodes").GetArrayLength());
        using var withNew = await _api.SignInAsync(user.Email, newSecret);
        Assert.Equal(HttpStatusCode.OK, (await c.GetAsync("/api/account")).StatusCode); // same session survives
        Assert.NotNull(await _api.LatestEmailAsync(user.Email, "authenticator_changed"));
    }

    [Fact]
    public async Task Antiforgery_token_is_required_on_state_changing_requests()
    {
        using var client = _api.Client();
        var resp = await client.SendAsync(HttpMethod.Post, "/api/auth/login", new { email = "a@example.test", password = TestApi.Password }, antiforgery: false);
        Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
        Assert.Equal("antiforgery", await TestClient.ProblemCodeAsync(resp));
    }

    [Fact]
    public async Task Cookies_are_host_prefixed_httponly_secure_and_strict()
    {
        var org = await _api.CreateOrgAsync();
        var email = $"c-{Guid.NewGuid():N}@example.test";
        var token = await _api.InviteAsync(org, email, Roles.Recruiter);
        using var client = _api.Client();
        var resp = await client.PostAsync("/api/auth/invites/accept", new { token, password = TestApi.Password });
        var cookie = resp.Headers.GetValues("Set-Cookie").Single(h => h.StartsWith("__Host-talent-reservoir=", StringComparison.Ordinal));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", cookie, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Unauthenticated_requests_get_401_and_wrong_roles_403()
    {
        using var anon = _api.Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/account")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/admin/users")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/auth/me")).StatusCode);

        var org = await _api.CreateOrgAsync();
        foreach (var role in new[] { Roles.Recruiter, Roles.HiringManager })
        {
            var user = await _api.CreateUserAsync(org, role);
            Assert.Equal(HttpStatusCode.Forbidden, (await user.Client.GetAsync("/api/admin/users")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await user.Client.PostAsync("/api/admin/invites", new { email = "x@example.test", role = Roles.Admin })).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await user.Client.GetAsync("/api/admin/audit")).StatusCode);
        }
    }

    [Fact]
    public async Task Logout_ends_the_session_server_side()
    {
        var org = await _api.CreateOrgAsync();
        var user = await _api.CreateUserAsync(org, Roles.Recruiter);
        await TestClient.EnsureAsync(await user.Client.PostAsync("/api/auth/logout"), HttpStatusCode.NoContent);
        Assert.Equal(HttpStatusCode.Unauthorized, (await user.Client.GetAsync("/api/account")).StatusCode);
        var rows = await _api.InScopeAsync(sp => sp.GetRequiredService<AppDbContext>().UserSessions.AsNoTracking()
            .Where(s => s.UserId == user.Id).ToListAsync());
        Assert.All(rows, s => Assert.NotNull(s.RevokedAt));
    }

    [Fact]
    public async Task Recovery_code_cannot_finish_a_sign_in_after_the_account_was_locked_or_deactivated()
    {
        var org = await _api.CreateOrgAsync();
        var user = await _api.CreateUserAsync(org, Roles.Recruiter);
        using var attacker = _api.Client();
        await TestClient.EnsureAsync(await attacker.PostAsync("/api/auth/login", new { email = user.Email, password = TestApi.Password }), HttpStatusCode.OK);
        // The victim notices and locks the account through a "this wasn't me" link.
        await _api.InScopeAsync(async sp =>
        {
            var users = sp.GetRequiredService<UserManager<TalentReservoir.Infrastructure.Identity.AppUser>>();
            var u = (await users.FindByIdAsync(user.Id.ToString()))!;
            await users.SetLockoutEndDateAsync(u, DateTimeOffset.MaxValue);
            return 0;
        });
        var resp = await attacker.PostAsync("/api/auth/login/2fa", new { recoveryCode = user.RecoveryCodes[1] });
        Assert.Equal(HttpStatusCode.Unauthorized, resp.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await attacker.GetAsync("/api/account")).StatusCode);
        // The code was not used up by the refused attempt.
        var left = await _api.InScopeAsync(async sp =>
        {
            var users = sp.GetRequiredService<UserManager<TalentReservoir.Infrastructure.Identity.AppUser>>();
            return await users.CountRecoveryCodesAsync((await users.FindByIdAsync(user.Id.ToString()))!);
        });
        Assert.Equal(10, left);
    }

    [Fact]
    public async Task A_rejected_new_password_does_not_use_up_the_recovery_code()
    {
        var org = await _api.CreateOrgAsync();
        var user = await _api.CreateUserAsync(org, Roles.Recruiter);
        using var client = _api.Client();
        await TestClient.EnsureAsync(await client.PostAsync("/api/auth/password/forgot", new { email = user.Email }), HttpStatusCode.Accepted);
        var link = TestApi.LinkFragment((await _api.LatestEmailAsync(user.Email, "password_reset"))!);
        var weak = await client.PostAsync("/api/auth/password/reset",
            new { userId = Guid.Parse(link["uid"]), token = link["token"], password = "password1234", recoveryCode = user.RecoveryCodes[2] });
        Assert.Equal(HttpStatusCode.BadRequest, weak.StatusCode);
        await TestClient.EnsureAsync(await client.PostAsync("/api/auth/password/reset",
            new { userId = Guid.Parse(link["uid"]), token = link["token"], password = "Copper-Meadow-Rivet-62", recoveryCode = user.RecoveryCodes[2] }), HttpStatusCode.NoContent);
    }

    [Fact]
    public async Task An_unfinished_account_cannot_be_opened_with_the_password_or_a_reset()
    {
        var org = await _api.CreateOrgAsync();
        var email = $"half-{Guid.NewGuid():N}@example.test";
        var token = await _api.InviteAsync(org, email, Roles.Recruiter);
        using (var invitee = _api.Client())
            await TestClient.EnsureAsync(await invitee.PostAsync("/api/auth/invites/accept", new { token, password = TestApi.Password }), HttpStatusCode.OK);
        // The invitee walked away before enrolling. Someone with the password cannot enrol their own app:
        using var other = _api.Client();
        var login = await other.PostAsync("/api/auth/login", new { email, password = TestApi.Password });
        Assert.Equal(HttpStatusCode.Forbidden, login.StatusCode);
        Assert.Equal("setup_link_required", await TestClient.ProblemCodeAsync(login));
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.GetAsync("/api/auth/me")).StatusCode);
        // ...and someone with the mailbox cannot use forgot-password either: no reset email is sent.
        await TestClient.EnsureAsync(await other.PostAsync("/api/auth/password/forgot", new { email }), HttpStatusCode.Accepted);
        Assert.Null(await _api.LatestEmailAsync(email, "password_reset"));
    }

    [Fact]
    public async Task Forgot_password_sends_at_most_one_email_per_five_minutes()
    {
        var org = await _api.CreateOrgAsync();
        var user = await _api.CreateUserAsync(org, Roles.Recruiter);
        using var client = _api.Client();
        for (var i = 0; i < 3; i++)
            await TestClient.EnsureAsync(await client.PostAsync("/api/auth/password/forgot", new { email = user.Email }), HttpStatusCode.Accepted);
        var count = await _api.InScopeAsync(sp => sp.GetRequiredService<AppDbContext>().SystemEmails
            .CountAsync(e => e.ToAddress == user.Email && e.Kind == "password_reset"));
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task Undeliverable_addresses_are_refused()
    {
        var org = await _api.CreateOrgAsync();
        var user = await _api.CreateUserAsync(org, Roles.Recruiter);
        await TestClient.EnsureAsync(await user.Client.PostAsync("/api/auth/step-up", new { password = TestApi.Password, code = TestApi.CurrentCode(user.Secret) }), HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.BadRequest, (await user.Client.PostAsync("/api/account/email", new { newEmail = "\"x@example.com" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await user.Client.PostAsync("/api/account/email", new { newEmail = "x(@example.com" })).StatusCode);
    }

    private Task<List<string>> AuditActionsAsync(Guid org) => _api.InScopeAsync(sp =>
        sp.GetRequiredService<AppDbContext>().AuditLog.AsNoTracking().Where(a => a.OrgId == org).Select(a => a.Action).ToListAsync());

    public void Dispose() => _api.Dispose();
}

/// <summary>A stolen cookie is useless once its session is revoked (server-side check, not just cookie deletion).</summary>
[Collection(PostgresGroup.Name)]
public sealed class SessionReplayTests(PostgresFixture pg) : IDisposable
{
    private readonly TestApi _api = new(pg);

    [Fact]
    public async Task A_copied_cookie_stops_working_after_logout()
    {
        var org = await _api.CreateOrgAsync();
        var user = await _api.CreateUserAsync(org, Roles.Recruiter);

        // Sign in on a client that does not manage cookies, so the cookie can be replayed by hand.
        var http = _api.Factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"), HandleCookies = false,
        });
        http.DefaultRequestHeaders.Add(TestIpStartupFilter.Header, TestApi.NextIp());
        var jar = new Dictionary<string, string>();
        async Task<HttpResponseMessage> Send(HttpMethod m, string path, object? body = null)
        {
            if (m != HttpMethod.Get)
            {
                using var afReq = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/antiforgery", UriKind.Relative));
                AddCookies(afReq);
                var afResp = await http.SendAsync(afReq);
                Capture(afResp);
                var token = (await afResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
                using var req = new HttpRequestMessage(m, new Uri(path, UriKind.Relative)) { Content = JsonContent.Create(body ?? new { }) };
                req.Headers.Add("X-XSRF-TOKEN", token);
                AddCookies(req);
                var resp = await http.SendAsync(req);
                Capture(resp);
                return resp;
            }
            using var get = new HttpRequestMessage(m, new Uri(path, UriKind.Relative));
            AddCookies(get);
            return await http.SendAsync(get);
        }
        void AddCookies(HttpRequestMessage r)
        {
            if (jar.Count > 0) r.Headers.Add("Cookie", string.Join("; ", jar.Select(kv => kv.Key + "=" + kv.Value)));
        }
        void Capture(HttpResponseMessage resp)
        {
            if (!resp.Headers.TryGetValues("Set-Cookie", out var values)) return;
            foreach (var v in values)
            {
                var pair = v.Split(';')[0].Split('=', 2);
                if (pair[1].Length == 0) jar.Remove(pair[0]); else jar[pair[0]] = pair[1];
            }
        }

        await TestClient.EnsureAsync(await Send(HttpMethod.Post, "/api/auth/login", new { email = user.Email, password = TestApi.Password }), HttpStatusCode.OK);
        await TestClient.EnsureAsync(await Send(HttpMethod.Post, "/api/auth/login/2fa", new { code = TestApi.CurrentCode(user.Secret) }), HttpStatusCode.OK);
        var stolen = jar["__Host-talent-reservoir"];
        Assert.Equal(HttpStatusCode.OK, (await Send(HttpMethod.Get, "/api/account")).StatusCode);

        await TestClient.EnsureAsync(await Send(HttpMethod.Post, "/api/auth/logout"), HttpStatusCode.NoContent);
        jar.Clear();
        jar["__Host-talent-reservoir"] = stolen;
        Assert.Equal(HttpStatusCode.Unauthorized, (await Send(HttpMethod.Get, "/api/account")).StatusCode);
    }

    public void Dispose() => _api.Dispose();
}
