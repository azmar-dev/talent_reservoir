using System.Net;
using System.Text;
using MailKit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Application.Mail;
using TalentReservoir.Domain.Mail;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Mail;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.IntegrationTests;

/// <summary>
/// Phase 13 (ADR 0022): the generic IMAP source against a real IMAP server (GreenMail). Acceptance: an IMAP mailbox
/// ingests correctly with no duplicates, and its flags are unchanged after a sync.
/// </summary>
[Collection(PostgresGroup.Name)]
public sealed class ImapSourceTests : IClassFixture<GreenMailFixture>, IDisposable
{
    private readonly GreenMailFixture _mail;
    private readonly TestApi _api;
    // GreenMail (the test server) reads an APPEND date with a 12-hour clock, so 12:xx UTC is stored as 00:xx. The
    // messages here span Now-5h..Now: when that window touches the 12 o'clock hour, the test runs as of 12:00 UTC.
    private static readonly DateTimeOffset Now = TestClock(DateTimeOffset.UtcNow);

    private static DateTimeOffset TestClock(DateTimeOffset utcNow) =>
        utcNow.Hour is >= 12 and < 18 ? new DateTimeOffset(utcNow.UtcDateTime.Date.AddHours(12), TimeSpan.Zero) : utcNow;
    private static readonly byte[] Pdf = Encoding.ASCII.GetBytes("%PDF-1.7\n% synthetic CV\n%%EOF\n");

    public ImapSourceTests(PostgresFixture pg, GreenMailFixture mail)
    {
        _mail = mail;
        // GreenMail runs on this machine: a loopback address the server owner must list, with its ports (ADR 0022).
        var listed = $"127.0.0.1:{mail.ImapsPort},127.0.0.1:{mail.ImapPort}";
        _api = new TestApi(pg, imapPrivateHosts: listed,
            services: s => s.AddMailIngestion(GraphApiSettings.Default, MailSyncSettings.Default, imap: ImapSettings.Parse(listed)));
    }

    public void Dispose() => _api.Dispose();

    // ---- helpers -------------------------------------------------------------------------------------

    private async Task<SignedInUser> AdminAsync(Guid org)
    {
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        await TestClient.EnsureAsync(await admin.Client.PostAsync("/api/auth/step-up", new { password = TestApi.Password, code = TestApi.CurrentCode(admin.Secret) }), HttpStatusCode.OK);
        return admin;
    }

    private object Body(string folder, string? pin = null, string password = GreenMailFixture.Password, int? port = null, string? host = null) => new
    {
        name = "IMAP CVs " + folder, kind = "Imap", address = GreenMailFixture.Address, folder, mode = "Both",
        imap = new { host = host ?? GreenMailFixture.Host, port = port ?? _mail.ImapsPort, security = "Tls", username = GreenMailFixture.Login, password, certificatePin = pin },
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

    private async Task<System.Text.Json.JsonElement> TestSourceAsync(SignedInUser admin, Guid id)
    {
        await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/admin/mail-sources/{id}/test"), HttpStatusCode.Accepted);
        await RunTestsAsync();
        return await admin.Client.GetJsonAsync($"/api/admin/mail-sources/{id}");
    }

    /// <summary>Creates the source, trusts GreenMail's self-signed certificate as an admin would, tests and enables it.</summary>
    private async Task<Guid> EnabledSourceAsync(Guid org, string folder)
    {
        var admin = await AdminAsync(org);
        var id = (await admin.Client.PostJsonAsync("/api/admin/mail-sources", Body(folder))).GetProperty("id").GetGuid();
        var untrusted = await TestSourceAsync(admin, id);
        Assert.Equal("Failed", untrusted.GetProperty("testStatus").GetString());
        var seen = untrusted.GetProperty("imap").GetProperty("seenCertificate").GetString()!;
        await TestClient.EnsureAsync(await admin.Client.PutAsync($"/api/admin/mail-sources/{id}",
            new { name = "IMAP CVs " + folder, address = GreenMailFixture.Address, folder, mode = "Both",
                  imap = new { host = GreenMailFixture.Host, port = _mail.ImapsPort, security = "Tls", username = GreenMailFixture.Login, password = (string?)null, certificatePin = seen } }),
            HttpStatusCode.OK);
        var tested = await TestSourceAsync(admin, id);
        Assert.True(tested.GetProperty("testStatus").GetString() == "Succeeded", tested.GetProperty("testMessage").GetString());
        await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/admin/mail-sources/{id}/enable"), HttpStatusCode.OK);
        return id;
    }

    private async Task SyncAllAsync(Guid org, Guid source)
    {
        for (var i = 0; i < 20; i++)
        {
            var r = await _api.InScopeAsync(async sp =>
            {
                sp.GetRequiredService<ITenantContext>().SetTenant(org);
                return await sp.GetRequiredService<MailSyncer>().SyncAsync(source, default);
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

    private static string Folder() => "CVs-" + Guid.NewGuid().ToString("N")[..8];

    // ---- acceptance ----------------------------------------------------------------------------------

    [Fact]
    public async Task An_imap_mailbox_ingests_correctly_with_no_duplicates_and_its_flags_are_unchanged()
    {
        var org = await _api.CreateOrgAsync();
        var folder = Folder();
        var withCv = await _mail.AppendAsync(folder, "Application – Accountant", Now.AddMinutes(-30), "Please find my CV attached & thanks",
            files: [new("cv.pdf", "application/pdf", Pdf)]);
        var forwarded = await _mail.AppendAsync(folder, "Fwd: CV", Now.AddMinutes(-20), nested: [new("inner-cv.pdf", "application/pdf", Pdf)]);
        var plain = await _mail.AppendAsync(folder, "A question", Now.AddMinutes(-10));
        for (var i = 0; i < 120; i++) await _mail.AppendAsync(folder, $"Bulk {i}", Now.AddHours(-5).AddMinutes(i)); // more than one page
        await _mail.AppendAsync("INBOX", "Not for us", Now.AddMinutes(-5)); // another folder
        var flagsBefore = await _mail.FlagsAsync(folder);

        var source = await EnabledSourceAsync(org, folder);
        await SyncAllAsync(org, source);
        var first = await MessagesAsync(org, source);
        Assert.Equal(123, first.Count);
        Assert.Equal(first.Count, first.Select(m => m.ProviderMessageId).Distinct().Count());

        var cv = first.Single(m => m.InternetMessageId == withCv);
        Assert.Equal("Application – Accountant", cv.Subject);
        Assert.Equal("applicant@example.test", cv.FromAddress);
        Assert.Equal("Sample Applicant", cv.FromName);
        Assert.Equal("Please find my CV attached & thanks", cv.BodyTextSnippet);
        Assert.Equal(1, cv.AttachmentCount);
        Assert.Equal(1, first.Single(m => m.InternetMessageId == forwarded).AttachmentCount); // the file inside the attached email
        Assert.Equal(0, first.Single(m => m.InternetMessageId == plain).AttachmentCount);
        Assert.InRange(cv.ReceivedAt, Now.AddMinutes(-31), Now.AddMinutes(-29));

        // Syncing again stores nothing new; new mail comes once.
        await SyncAllAsync(org, source);
        Assert.Equal(123, (await MessagesAsync(org, source)).Count);
        var later = await _mail.AppendAsync(folder, "CV, second try", Now.AddMinutes(-1), files: [new("cv2.pdf", "application/pdf", Pdf)]);
        await SyncAllAsync(org, source);
        await SyncAllAsync(org, source);
        var after = await MessagesAsync(org, source);
        Assert.Equal(124, after.Count);
        Assert.Single(after, m => m.InternetMessageId == later);

        // Attachments are read by part (BODY.PEEK[section]); the bytes are the file's.
        await _api.InScopeAsync(async sp =>
        {
            var imap = sp.GetServices<IMailSource>().OfType<ImapMailSource>().Single();
            var src = await sp.GetRequiredService<AppDbContext>().MailSources.AsNoTracking().IgnoreQueryFilters().SingleAsync(s => s.Id == source);
            var config = sp.GetRequiredService<MailSourceSecrets>().ConfigOf(src);
            var file = Assert.Single(await imap.ListAttachmentsAsync(config, cv.ProviderMessageId, default));
            Assert.Equal("2", file.Id);
            Assert.False(file.Nested);
            await using (var stream = await imap.OpenAttachmentAsync(config, cv.ProviderMessageId, file.Id, default))
            {
                using var copy = new MemoryStream();
                await stream.CopyToAsync(copy);
                Assert.Equal(Pdf, copy.ToArray());
            }
            // The file inside the attached email is found by its section inside it (RFC 3501 §6.4.5). GreenMail cannot
            // serve such nested sections (it fails with a ClassCastException), so its download is not tried here.
            var inner = Assert.Single(await imap.ListAttachmentsAsync(config, first.Single(x => x.InternetMessageId == forwarded).ProviderMessageId, default));
            Assert.Equal("2.2", inner.Id);
            Assert.True(inner.Nested);
            Assert.Equal("inner-cv.pdf", inner.Name);
            return 0;
        });

        // Read-only (rule 6): no message was marked read or otherwise changed by the syncs and downloads.
        var flagsAfter = await _mail.FlagsAsync(folder);
        foreach (var (uid, flags) in flagsBefore) Assert.Equal(flags, flagsAfter[uid]);
        Assert.All(flagsAfter.Values, f => Assert.False(f.HasFlag(MessageFlags.Seen)));
    }

    [Fact]
    public async Task A_renumbered_folder_is_read_again_without_duplicates_and_keeps_its_rows()
    {
        var org = await _api.CreateOrgAsync();
        var folder = Folder();
        for (var i = 0; i < 5; i++) await _mail.AppendAsync(folder, $"CV {i}", Now.AddMinutes(-10 + i), files: [new($"cv{i}.pdf", "application/pdf", Pdf)]);
        var source = await EnabledSourceAsync(org, folder);
        await SyncAllAsync(org, source);
        var before = await MessagesAsync(org, source);
        var validityBefore = ImapSyncState.Parse((await SourceAsync(org, source)).SyncState).UidValidity;

        await _mail.RenumberAsync(folder);
        await SyncAllAsync(org, source);
        var after = await MessagesAsync(org, source);
        var validityAfter = ImapSyncState.Parse((await SourceAsync(org, source)).SyncState).UidValidity;
        Assert.NotEqual(validityBefore, validityAfter);
        Assert.Equal(before.Select(m => m.Id).Order(), after.Select(m => m.Id).Order()); // the same rows
        Assert.All(after, m => Assert.Matches($"^[0-9a-f]{{8}}:{validityAfter}:[0-9]+$", m.ProviderMessageId)); // with the new numbers
    }

    [Fact]
    public async Task A_new_delivery_reusing_a_stored_message_id_is_stored_and_does_not_take_over_the_old_row()
    {
        var org = await _api.CreateOrgAsync();
        var folder = Folder();
        var original = await _mail.AppendAsync(folder, "CV", Now.AddMinutes(-10), files: [new("cv.pdf", "application/pdf", Pdf)]);
        var source = await EnabledSourceAsync(org, folder);
        await SyncAllAsync(org, source);
        var before = Assert.Single(await MessagesAsync(org, source));

        // Same Message-ID and sender, new UID under the same UIDVALIDITY: not a renumbering (review M1).
        await _mail.AppendAsync(folder, "Something else", Now.AddMinutes(-5), messageId: original.Trim('<', '>'));
        await SyncAllAsync(org, source);
        var after = await MessagesAsync(org, source);
        Assert.Equal(2, after.Count);
        Assert.Equal(before.ProviderMessageId, after.Single(m => m.Id == before.Id).ProviderMessageId);
    }

    // ---- connection and settings ---------------------------------------------------------------------

    [Fact]
    public async Task Untrusted_certificates_wrong_passwords_and_internal_hosts_are_refused()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await AdminAsync(org);

        // Unlisted private addresses and odd ports are refused before anything connects.
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync("/api/admin/mail-sources", Body("INBOX", host: "10.1.2.3", port: 993))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync("/api/admin/mail-sources", Body("INBOX", host: "169.254.169.254", port: 993))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync("/api/admin/mail-sources", Body("INBOX", host: "postgres", port: 993))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync("/api/admin/mail-sources", Body("INBOX", host: "imap.example.com", port: 5432))).StatusCode);

        // A self-signed certificate is not trusted until pinned; the test shows its fingerprint.
        var id = (await admin.Client.PostJsonAsync("/api/admin/mail-sources", Body("INBOX"))).GetProperty("id").GetGuid();
        var untrusted = await TestSourceAsync(admin, id);
        Assert.Equal("Failed", untrusted.GetProperty("testStatus").GetString());
        Assert.Contains("not trusted", untrusted.GetProperty("testMessage").GetString(), StringComparison.Ordinal);
        Assert.Matches("^[0-9A-F]{64}$", untrusted.GetProperty("imap").GetProperty("seenCertificate").GetString());

        // A wrong pin, then the right pin with a wrong password.
        var wrongPin = new string('A', 64);
        var updated = await admin.Client.PutAsync($"/api/admin/mail-sources/{id}", new { name = "IMAP CVs INBOX", address = GreenMailFixture.Address, folder = "INBOX", mode = "Both",
            imap = new { host = GreenMailFixture.Host, port = _mail.ImapsPort, security = "Tls", username = GreenMailFixture.Login, password = (string?)null, certificatePin = wrongPin } });
        await TestClient.EnsureAsync(updated, HttpStatusCode.OK);
        var changed = await TestSourceAsync(admin, id);
        Assert.Contains("certificate changed", changed.GetProperty("testMessage").GetString(), StringComparison.Ordinal);
        var seen = changed.GetProperty("imap").GetProperty("seenCertificate").GetString();
        await TestClient.EnsureAsync(await admin.Client.PutAsync($"/api/admin/mail-sources/{id}", new { name = "IMAP CVs INBOX", address = GreenMailFixture.Address, folder = "INBOX", mode = "Both",
            imap = new { host = GreenMailFixture.Host, port = _mail.ImapsPort, security = "Tls", username = GreenMailFixture.Login, password = "wrong-password", certificatePin = seen } }), HttpStatusCode.OK);
        var refused = await TestSourceAsync(admin, id);
        Assert.Equal("Failed", refused.GetProperty("testStatus").GetString());
        Assert.Contains("refused the user name or password", refused.GetProperty("testMessage").GetString(), StringComparison.Ordinal);

        // Pinning is audited with the fingerprint; the password is never returned.
        Assert.True(await _api.InScopeAsync(sp => sp.GetRequiredService<AppDbContext>().AuditLog.AsNoTracking()
            .AnyAsync(a => a.Action == AuditActions.MailSourceCertificateTrusted && a.EntityId == id.ToString())));
        var raw = (await admin.Client.GetJsonAsync($"/api/admin/mail-sources/{id}")).GetRawText();
        Assert.DoesNotContain("wrong-password", raw, StringComparison.Ordinal);
        Assert.DoesNotContain(GreenMailFixture.Password, raw, StringComparison.Ordinal);

        // Changing the server, password or pin needs step-up.
        var fresh = await _api.SignInAsync(admin.Email, admin.Secret);
        Assert.Equal("step_up_required", await TestClient.ProblemCodeAsync(await fresh.PutAsync($"/api/admin/mail-sources/{id}", new { name = "IMAP CVs INBOX", address = GreenMailFixture.Address, folder = "INBOX", mode = "Both",
            imap = new { host = GreenMailFixture.Host, port = _mail.ImapsPort, security = "Tls", username = GreenMailFixture.Login, password = (string?)null, certificatePin = (string?)null } })));
    }

    [Fact]
    public async Task The_worker_refuses_internal_addresses_that_the_server_owner_did_not_list()
    {
        var unlisted = ImapSettings.Default;
        var e = await Assert.ThrowsAsync<MailSourceException>(() => ImapEndpointGuard.ResolveAsync("localhost", 993, unlisted, default));
        Assert.True(e.Permanent);
        await Assert.ThrowsAsync<MailSourceException>(() => ImapEndpointGuard.ResolveAsync("127.0.0.1", 993, unlisted, default));
        await Assert.ThrowsAsync<MailSourceException>(() => ImapEndpointGuard.ResolveAsync("imap.example.com", 25, unlisted, default));
        // A listed host may use only its listed port (review L4).
        var listed = ImapSettings.Parse("127.0.0.1:3993");
        Assert.NotEmpty(await ImapEndpointGuard.ResolveAsync("127.0.0.1", 3993, listed, default));
        await Assert.ThrowsAsync<MailSourceException>(() => ImapEndpointGuard.ResolveAsync("127.0.0.1", 5432, listed, default));
        // No such name and an internal name read the same (review L6).
        var missing = await Assert.ThrowsAsync<MailSourceException>(() => ImapEndpointGuard.ResolveAsync("no-such-host.invalid", 993, unlisted, default));
        Assert.Equal(e.Message, missing.Message);
    }
}
