using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Application.Mail;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Mail;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Mail;
using TalentReservoir.Infrastructure.Persistence;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;

namespace TalentReservoir.IntegrationTests;

/// <summary>Phase 3: Graph delta sync against a fake Graph (WireMock.Net), connection tests and the admin API.</summary>
[Collection(PostgresGroup.Name)]
public sealed class MailSourceTests : IDisposable
{
    private readonly FakeGraph _graph = new();
    private readonly TestApi _api;
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;

    public MailSourceTests(PostgresFixture pg)
    {
        _api = new TestApi(pg, services: s => s.AddMailIngestion(_graph.Settings, MailSyncSettings.Default));
    }

    // ---- helpers -------------------------------------------------------------------------------------

    private async Task<Guid> AddSourceAsync(Guid org, string name = "CVs", MailSourceMode mode = MailSourceMode.Both, DateTimeOffset? backfillBefore = null,
        string secret = FakeGraph.GoodSecret) => await _api.InScopeAsync(async sp =>
    {
        sp.GetRequiredService<ITenantContext>().SetTenant(org);
        var db = sp.GetRequiredService<AppDbContext>();
        var source = new MailSource
        {
            Id = Guid.CreateVersion7(), OrgId = org, Name = name, Kind = MailSourceKind.Graph, Address = "cv@example.test", Mode = mode,
            Enabled = true, BackfillBefore = backfillBefore ?? Now.AddDays(-30), TestStatus = MailSourceTestStatus.Succeeded,
            TenantId = FakeGraph.Tenant, ClientId = FakeGraph.ClientId,
        };
        source.ConfigEncrypted = sp.GetRequiredService<MailSourceSecrets>().Protect(org, source.Id, new MailSecret { ClientSecret = secret });
        db.MailSources.Add(source);
        await db.SaveChangesAsync();
        return source.Id;
    });

    private Task<MailSyncer.Result?> SyncAsync(Guid org, Guid source) => _api.InScopeAsync(sp =>
    {
        sp.GetRequiredService<ITenantContext>().SetTenant(org);
        return sp.GetRequiredService<MailSyncer>().SyncAsync(source, default);
    });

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

    private static string Id() => "AAMk" + Guid.NewGuid().ToString("N");

    // ---- sync ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Emails_of_an_erased_candidate_are_never_taken_in_again()
    {
        var org = await _api.CreateOrgAsync();
        string m1 = Id(), m2 = Id();
        _graph.InitialDelta(new Dictionary<string, object>
        {
            ["value"] = new[] { FakeGraph.Message(m1, "CV", Now.AddMinutes(-10)), FakeGraph.Message(m2, "CV", Now.AddMinutes(-9)) },
            ["@odata.deltaLink"] = _graph.DeltaLink("d1"),
        });
        var source = await AddSourceAsync(org);
        await _api.InScopeAsync(sp =>
        {
            sp.GetRequiredService<ITenantContext>().SetTenant(org);
            var db = sp.GetRequiredService<AppDbContext>();
            db.ErasedMessages.Add(new Domain.Candidates.ErasedMessage { Key = Domain.Candidates.Erasure.MessageKey(source, m1), ErasureId = Guid.NewGuid() });
            return db.SaveChangesAsync();
        });

        Assert.Equal(1, (await SyncAsync(org, source))!.Stored);
        Assert.Equal([m2], (await MessagesAsync(org, source)).Select(m => m.ProviderMessageId));
    }

    [Fact]
    public async Task Emails_from_a_blocked_sender_are_skipped_and_the_mailbox_is_untouched()
    {
        var org = await _api.CreateOrgAsync();
        string m1 = Id(), m2 = Id();
        _graph.InitialDelta(new Dictionary<string, object>
        {
            ["value"] = new[]
            {
                FakeGraph.Message(m1, "Offer", Now.AddMinutes(-10), from: "Sales@Vendor.example.test"),
                FakeGraph.Message(m2, "CV", Now.AddMinutes(-9)),
            },
            ["@odata.deltaLink"] = _graph.DeltaLink("d1"),
        });
        var source = await AddSourceAsync(org);
        var block = Guid.CreateVersion7();
        await _api.InScopeAsync(sp =>
        {
            sp.GetRequiredService<ITenantContext>().SetTenant(org);
            var db = sp.GetRequiredService<AppDbContext>();
            db.BlockedSenders.Add(new Domain.Mail.BlockedSender { Id = block, Address = "sales@vendor.example.test", BlockedAt = Now });
            return db.SaveChangesAsync();
        });

        Assert.Equal(1, (await SyncAsync(org, source))!.Stored); // the address matches in any case
        Assert.Equal([m2], (await MessagesAsync(org, source)).Select(m => m.ProviderMessageId));
        Assert.NotNull(await _api.InScopeAsync(sp =>
        {
            sp.GetRequiredService<ITenantContext>().SetTenant(org);
            return sp.GetRequiredService<AppDbContext>().BlockedSenders.AsNoTracking().Where(b => b.Id == block).Select(b => b.LastSkippedAt).SingleAsync();
        }));
    }

    [Fact]
    public async Task An_erased_email_is_not_taken_in_again_through_another_mailbox()
    {
        // The same email (Message-ID and sender) reaches a mailbox that had not synced it when the candidate was erased,
        // or one added later: it must stay out too (security review P11 M3).
        var org = await _api.CreateOrgAsync();
        string m1 = Id(), m2 = Id();
        _graph.InitialDelta(new Dictionary<string, object>
        {
            ["value"] = new[] { FakeGraph.Message(m1, "CV", Now.AddMinutes(-10), internetId: "<erased@mail.example.test>"), FakeGraph.Message(m2, "CV", Now.AddMinutes(-9)) },
            ["@odata.deltaLink"] = _graph.DeltaLink("d1"),
        });
        var source = await AddSourceAsync(org);
        await _api.InScopeAsync(sp =>
        {
            sp.GetRequiredService<ITenantContext>().SetTenant(org);
            var db = sp.GetRequiredService<AppDbContext>();
            db.ErasedMessages.Add(new Domain.Candidates.ErasedMessage
            {
                Key = Domain.Candidates.Erasure.CopyKey("<erased@mail.example.test>", "applicant@example.test"), ErasureId = Guid.NewGuid(),
            });
            return db.SaveChangesAsync();
        });

        Assert.Equal(1, (await SyncAsync(org, source))!.Stored);
        Assert.Equal([m2], (await MessagesAsync(org, source)).Select(m => m.ProviderMessageId));
    }

    [Fact]
    public async Task Delta_sync_stores_pages_attributes_jobs_and_persists_the_position()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var created = await admin.Client.PostAsync("/api/jobs", new { title = "Accountant" });
        await TestClient.EnsureAsync(created, HttpStatusCode.Created);
        var job = await created.Content.ReadFromJsonAsync<JsonElement>();
        var jobId = job.GetProperty("id").GetGuid();
        var code = job.GetProperty("code").GetString()!;
        await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/jobs/{jobId}/status", new { status = "Open" }), HttpStatusCode.OK);

        string m1 = Id(), m2 = Id(), m3 = Id();
        _graph.InitialDelta(new Dictionary<string, object>
        {
            ["value"] = new[] { FakeGraph.Message(m1, $"Application {code} – Accountant", Now.AddMinutes(-10), attachments: true), FakeGraph.Message(m2, "Hello", Now.AddMinutes(-9)) },
            ["@odata.nextLink"] = _graph.NextLink("p2"),
        });
        _graph.Page("p2", new Dictionary<string, object>
        {
            ["value"] = new object[] { FakeGraph.Message(m3, "CV", Now.AddMinutes(-8)), new Dictionary<string, object> { ["id"] = Id(), ["@removed"] = new { reason = "deleted" } } },
            ["@odata.deltaLink"] = _graph.DeltaLink("d1"),
        });
        _graph.Attachments(m1, new
        {
            value = new object[]
            {
                new Dictionary<string, object> { ["@odata.type"] = "#microsoft.graph.fileAttachment", ["id"] = "a1", ["name"] = "cv.pdf", ["contentType"] = "application/pdf", ["size"] = 1000, ["isInline"] = false },
                new Dictionary<string, object> { ["@odata.type"] = "#microsoft.graph.fileAttachment", ["id"] = "a2", ["name"] = "logo.png", ["contentType"] = "image/png", ["size"] = 100, ["isInline"] = true },
                new Dictionary<string, object> { ["@odata.type"] = "#microsoft.graph.itemAttachment", ["id"] = "a3", ["name"] = "Fwd: CV", ["size"] = 2000, ["isInline"] = false },
            },
        });
        _graph.ItemAttachment(m1, "a3", new Dictionary<string, object>
        {
            ["id"] = "a3",
            ["item"] = new { attachments = new object[] { new Dictionary<string, object> { ["@odata.type"] = "#microsoft.graph.fileAttachment", ["id"] = "n1", ["name"] = "old-cv.docx", ["contentType"] = "application/octet-stream", ["size"] = 5, ["isInline"] = false, ["contentBytes"] = Convert.ToBase64String("hello"u8.ToArray()) } } },
        });
        _graph.Delta("d1", new Dictionary<string, object> { ["value"] = Array.Empty<object>(), ["@odata.deltaLink"] = _graph.DeltaLink("d2") });

        var source = await AddSourceAsync(org);
        var first = await SyncAsync(org, source);
        Assert.Equal(3, first!.Stored);

        var messages = await MessagesAsync(org, source);
        Assert.Equal([m1, m2, m3], messages.Select(m => m.ProviderMessageId));
        var applied = messages[0];
        Assert.Equal(jobId, applied.JobId);
        Assert.Equal(JobMatch.Exact, applied.JobMatch);
        Assert.Equal(2, applied.AttachmentCount); // cv.pdf and the file inside the forwarded email; not the inline logo
        Assert.Equal("applicant@example.test", applied.FromAddress);
        Assert.False(applied.IsBacklog);
        Assert.Equal(JobMatch.None, messages[1].JobMatch);

        // The message with attachments is handed to the threat pipeline (Phase 4), in the same transaction.
        var jobs = await _api.InScopeAsync(sp =>
        {
            sp.GetRequiredService<ITenantContext>().SetTenant(org);
            return sp.GetRequiredService<AppDbContext>().PipelineJobs.AsNoTracking().ToListAsync();
        });
        var queued = Assert.Single(jobs);
        Assert.Equal((PipelineKinds.MessageAttachments, applied.Id, PipelinePriority.Live), (queued.Kind, queued.EntityId, queued.Priority));

        var state = GraphSyncState.Parse((await SourceAsync(org, source)).SyncState);
        Assert.Equal(_graph.DeltaLink("d1"), state.DeltaLink);
        Assert.Null(state.NextLink);

        // A "restart": a new scope (new syncer) continues from the stored delta link; nothing is stored twice.
        var second = await SyncAsync(org, source);
        Assert.Equal(0, second!.Stored);
        Assert.Equal(3, (await MessagesAsync(org, source)).Count);
        Assert.Contains(_graph.Requests, r => r.Method == "GET" && r.Path.EndsWith("/messages/delta", StringComparison.Ordinal));
        Assert.Equal(_graph.DeltaLink("d2"), GraphSyncState.Parse((await SourceAsync(org, source)).SyncState).DeltaLink);

        // Read-only (rule 6): only GETs reach Graph; the only POST is the token request.
        Assert.All(_graph.Requests.Where(r => r.Path.StartsWith("/v1.0/", StringComparison.Ordinal)), r => Assert.Equal("GET", r.Method));
        var src = await SourceAsync(org, source);
        Assert.Null(src.LastError);
        Assert.NotNull(src.LastSuccessAt);
    }

    [Fact]
    public async Task An_expired_delta_token_reads_the_folder_again_without_duplicates()
    {
        var org = await _api.CreateOrgAsync();
        string m1 = Id(), m2 = Id();
        _graph.InitialDelta(new Dictionary<string, object>
        {
            ["value"] = new[] { FakeGraph.Message(m1, "CV", Now.AddMinutes(-5)), FakeGraph.Message(m2, "CV 2", Now.AddMinutes(-4)) },
            ["@odata.deltaLink"] = _graph.DeltaLink("old"),
        });
        _graph.DeltaGone("old");
        var source = await AddSourceAsync(org);
        await SyncAsync(org, source);
        Assert.Equal(2, (await MessagesAsync(org, source)).Count);

        var again = await SyncAsync(org, source); // 410 → full enumeration → same two messages
        Assert.Equal(0, again!.Stored);
        Assert.Equal(2, (await MessagesAsync(org, source)).Count);
        Assert.Null((await SourceAsync(org, source)).LastError);
    }

    [Fact]
    public async Task The_same_email_in_two_mailboxes_is_one_submission()
    {
        var org = await _api.CreateOrgAsync();
        var internetId = $"<{Guid.NewGuid():N}@mail.example.test>";
        _graph.InitialDelta(new Dictionary<string, object>
        {
            ["value"] = new[] { FakeGraph.Message(Id(), "CV", Now.AddMinutes(-5), internetId) },
            ["@odata.deltaLink"] = _graph.DeltaLink("x"),
        });
        var first = await AddSourceAsync(org, "Careers");
        var second = await AddSourceAsync(org, "HR");
        await SyncAsync(org, first);
        await SyncAsync(org, second);
        var original = Assert.Single(await MessagesAsync(org, first));
        var copy = Assert.Single(await MessagesAsync(org, second));
        Assert.Null(original.DuplicateOfId);
        Assert.Equal(original.Id, copy.DuplicateOfId);
    }

    [Fact]
    public async Task Modes_decide_which_messages_are_kept_and_which_are_backlog()
    {
        var org = await _api.CreateOrgAsync();
        string old = Id(), recent = Id();
        _graph.InitialDelta(new Dictionary<string, object>
        {
            ["value"] = new[] { FakeGraph.Message(old, "Old CV", Now.AddDays(-60)), FakeGraph.Message(recent, "New CV", Now.AddMinutes(-1)) },
            ["@odata.deltaLink"] = _graph.DeltaLink("m"),
        });
        var live = await AddSourceAsync(org, "Live", MailSourceMode.Live);
        var both = await AddSourceAsync(org, "Both", MailSourceMode.Both);
        await SyncAsync(org, live);
        await SyncAsync(org, both);
        Assert.Equal([recent], (await MessagesAsync(org, live)).Select(m => m.ProviderMessageId));
        var all = await MessagesAsync(org, both);
        Assert.Equal([true, false], all.Select(m => m.IsBacklog));
    }

    [Fact]
    public async Task Throttling_is_retried_after_the_requested_delay()
    {
        var org = await _api.CreateOrgAsync();
        var m = Id();
        _graph.Server.Given(Request.Create().WithPath(new WireMock.Matchers.WildcardMatcher("/v1.0/users/*/mailFolders/inbox/messages/delta")).UsingGet())
            .InScenario("throttle").WillSetStateTo("throttled").AtPriority(0)
            .RespondWith(Response.Create().WithStatusCode(429).WithHeader("Retry-After", "1"));
        _graph.Server.Given(Request.Create().WithPath(new WireMock.Matchers.WildcardMatcher("/v1.0/users/*/mailFolders/inbox/messages/delta")).UsingGet())
            .InScenario("throttle").WhenStateIs("throttled").AtPriority(0)
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json").WithBody(JsonSerializer.Serialize(new Dictionary<string, object>
            {
                ["value"] = new[] { FakeGraph.Message(m, "CV", Now) },
                ["@odata.deltaLink"] = _graph.DeltaLink("t"),
            })));
        var source = await AddSourceAsync(org);
        var result = await SyncAsync(org, source);
        Assert.Equal(1, result!.Stored);
        Assert.Equal(2, _graph.Requests.Count(r => r.Path.EndsWith("/messages/delta", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Links_to_other_hosts_are_not_followed()
    {
        var org = await _api.CreateOrgAsync();
        _graph.InitialDelta(new Dictionary<string, object>
        {
            ["value"] = new[] { FakeGraph.Message(Id(), "CV", Now) },
            ["@odata.nextLink"] = "https://attacker.example.test/collect?token=x",
        });
        var source = await AddSourceAsync(org);
        await SyncAsync(org, source);
        var s = await SourceAsync(org, source);
        Assert.Contains("another host", s.LastError, StringComparison.Ordinal);
        Assert.Equal(1, s.ConsecutiveFailures);
        Assert.Empty(await MessagesAsync(org, source)); // the page was not committed with a bad position
        Assert.True(s.NextSyncAt > DateTimeOffset.UtcNow.AddSeconds(30)); // backs off
    }

    [Fact]
    public async Task Wrong_credentials_are_reported_without_the_secret()
    {
        var org = await _api.CreateOrgAsync();
        var source = await AddSourceAsync(org, secret: "wrong-secret-value");
        await SyncAsync(org, source);
        var s = await SourceAsync(org, source);
        Assert.Contains("invalid_client", s.LastError, StringComparison.Ordinal);
        Assert.Contains("AADSTS7000215", s.LastError, StringComparison.Ordinal);
        Assert.DoesNotContain("wrong-secret-value", s.LastError, StringComparison.Ordinal);
        Assert.DoesNotContain("Trace ID", s.LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Attachments_stream_large_files_and_unpack_forwarded_emails()
    {
        var org = await _api.CreateOrgAsync();
        var source = await AddSourceAsync(org);
        var messageId = Id();
        var big = new byte[5 * 1024 * 1024];
        Random.Shared.NextBytes(big);
        _graph.AttachmentValue(messageId, "big", big);
        _graph.ItemAttachment(messageId, "fwd", new Dictionary<string, object>
        {
            ["id"] = "fwd",
            ["item"] = new { attachments = new object[] { new Dictionary<string, object> { ["@odata.type"] = "#microsoft.graph.fileAttachment", ["id"] = "inner", ["name"] = "cv.pdf", ["size"] = 3, ["contentBytes"] = Convert.ToBase64String([1, 2, 3]) } } },
        });

        await _api.InScopeAsync(async sp =>
        {
            sp.GetRequiredService<ITenantContext>().SetTenant(org);
            var src = await sp.GetRequiredService<AppDbContext>().MailSources.AsNoTracking().SingleAsync(s => s.Id == source);
            var config = sp.GetRequiredService<MailSourceSecrets>().ConfigOf(src);
            var graph = sp.GetRequiredService<GraphMailSource>();

            await using (var stream = await graph.OpenAttachmentAsync(config, messageId, "big", default))
            {
                using var copy = new MemoryStream();
                await stream.CopyToAsync(copy);
                Assert.Equal(big, copy.ToArray());
            }
            await using (var stream = await graph.OpenAttachmentAsync(config, messageId, "fwd|inner", default))
            {
                using var copy = new MemoryStream();
                await stream.CopyToAsync(copy);
                Assert.Equal(new byte[] { 1, 2, 3 }, copy.ToArray());
            }
            return 0;
        });
    }

    [Fact]
    public async Task One_bad_email_never_blocks_the_mailbox()
    {
        var org = await _api.CreateOrgAsync();
        string emoji = Id(), broken = Id(), huge = Id(), weird = Id(), fine = Id();
        // 199 ASCII characters then an emoji: the 200-character cut falls inside the surrogate pair.
        var longName = new string('a', 199) + "😀 tail";
        var spoof = "Invoice \u202Efdp.exe"; // right-to-left override
        _graph.InitialDelta(new Dictionary<string, object>
        {
            ["value"] = new object[]
            {
                new Dictionary<string, object>
                {
                    ["id"] = emoji, ["subject"] = new string('s', 999) + "😀", ["receivedDateTime"] = Now.UtcDateTime.ToString("o", System.Globalization.CultureInfo.InvariantCulture),
                    ["from"] = new { emailAddress = new { name = longName, address = "x@example.test" } }, ["hasAttachments"] = false,
                },
                FakeGraph.Message(broken, spoof, Now, attachments: true),
                FakeGraph.Message(huge, "Forwarded", Now, attachments: true),
                new Dictionary<string, object> { ["id"] = weird, ["subject"] = 42, ["receivedDateTime"] = Now.UtcDateTime.ToString("o", System.Globalization.CultureInfo.InvariantCulture), ["hasAttachments"] = "yes" },
                FakeGraph.Message(fine, "CV", Now),
            },
            ["@odata.deltaLink"] = _graph.DeltaLink("bad"),
        });
        // The forwarded email's expansion fails; another one is too large to expand.
        _graph.Attachments(broken, new { value = new object[] { new Dictionary<string, object> { ["@odata.type"] = "#microsoft.graph.itemAttachment", ["id"] = "i1", ["size"] = 100 } } });
        _graph.Server.Given(Request.Create().WithPath(new WireMock.Matchers.WildcardMatcher($"/v1.0/users/*/messages/{broken}/attachments/i1")).UsingGet())
            .RespondWith(Response.Create().WithStatusCode(400).WithBodyAsJson(new { error = new { code = "ErrorInvalidRequest", message = "x" } }));
        _graph.Attachments(huge, new { value = new object[] { new Dictionary<string, object> { ["@odata.type"] = "#microsoft.graph.itemAttachment", ["id"] = "i2", ["size"] = 200L * 1024 * 1024 } } });

        var source = await AddSourceAsync(org);
        var result = await SyncAsync(org, source);
        Assert.Equal(5, result!.Stored);
        var messages = (await MessagesAsync(org, source)).ToDictionary(m => m.ProviderMessageId);
        Assert.Equal(new string('a', 199), messages[emoji].FromName); // cut before the emoji, never inside it
        Assert.Equal(999, messages[emoji].Subject!.Length); // 999 + the 2-unit emoji does not fit in 1000
        Assert.Equal("Invoice fdp.exe", messages[broken].Subject); // bidi override removed
        Assert.False(messages[broken].AttachmentsListed);
        Assert.False(messages[huge].AttachmentsListed);
        Assert.DoesNotContain(_graph.Requests, r => r.Path.EndsWith("/attachments/i2", StringComparison.Ordinal)); // not expanded
        Assert.Null(messages[weird].Subject);
        Assert.True(messages[fine].AttachmentsListed);
        Assert.Null((await SourceAsync(org, source)).LastError);
    }

    [Fact]
    public async Task Copies_count_only_when_the_sender_matches_too()
    {
        var org = await _api.CreateOrgAsync();
        var internetId = $"<{Guid.NewGuid():N}@mail.example.test>";
        var first = await AddSourceAsync(org, "Careers");
        var second = await AddSourceAsync(org, "HR");
        _graph.InitialDelta(new Dictionary<string, object>
        {
            ["value"] = new[] { FakeGraph.Message(Id(), "CV", Now, internetId) },
            ["@odata.deltaLink"] = _graph.DeltaLink("c1"),
        });
        await SyncAsync(org, first);
        // Same Message-ID from another sender (forged or reused): not a copy.
        var copy = await _api.InScopeAsync(async sp =>
        {
            sp.GetRequiredService<ITenantContext>().SetTenant(org);
            var db = sp.GetRequiredService<AppDbContext>();
            var syncer = ActivatorUtilities.CreateInstance<MailSyncer>(sp, (IEnumerable<IMailSource>)new IMailSource[]
            {
                new StaticSource(new RemoteMessage(Id(), internetId, Now, "someone.else@example.test", null, "CV", null, false)),
            });
            await syncer.SyncAsync(second, default);
            return await db.MailMessages.AsNoTracking().SingleAsync(m => m.SourceId == second);
        });
        Assert.Null(copy.DuplicateOfId);
    }

    private sealed class StaticSource(RemoteMessage message) : IMailSource
    {
        public MailSourceKind Kind => MailSourceKind.Graph;
        public Task<SyncBatch> FetchChangesAsync(MailSourceConfig config, string? state, CancellationToken ct) =>
            Task.FromResult(new SyncBatch([message], "{}", false));
        public Task<IReadOnlyList<RemoteAttachment>> ListAttachmentsAsync(MailSourceConfig config, string messageId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Stream> OpenAttachmentAsync(MailSourceConfig config, string messageId, string attachmentId, CancellationToken ct) => throw new NotSupportedException();
        public Task<ConnectionTestResult> TestAsync(MailSourceConfig config, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task Redirects_are_not_followed()
    {
        var org = await _api.CreateOrgAsync();
        _graph.Server.Given(Request.Create().WithPath(new WireMock.Matchers.WildcardMatcher("/v1.0/users/*/mailFolders/inbox/messages/delta")).UsingGet())
            .AtPriority(0).RespondWith(Response.Create().WithStatusCode(302).WithHeader("Location", "https://attacker.example.test/steal"));
        var source = await AddSourceAsync(org);
        await SyncAsync(org, source);
        Assert.Contains("302", (await SourceAsync(org, source)).LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_credential_with_tenant_wide_mail_permissions_fails_the_test()
    {
        var org = await _api.CreateOrgAsync();
        var source = await AddSourceAsync(org, secret: FakeGraph.TenantWideSecret);
        var result = await _api.InScopeAsync(async sp =>
        {
            sp.GetRequiredService<ITenantContext>().SetTenant(org);
            var src = await sp.GetRequiredService<AppDbContext>().MailSources.AsNoTracking().SingleAsync(x => x.Id == source);
            return await sp.GetRequiredService<GraphMailSource>().TestAsync(sp.GetRequiredService<MailSourceSecrets>().ConfigOf(src), default);
        });
        Assert.False(result.Ok);
        Assert.Contains("Mail.Read", result.Message, StringComparison.Ordinal);
        Assert.Contains("every mailbox", result.Message, StringComparison.Ordinal);
    }

    /// <summary>A provider that changes the source's settings (as an admin would) while a page is being fetched.</summary>
    private sealed class ChangingSource(Func<Task> change) : IMailSource
    {
        public MailSourceKind Kind => MailSourceKind.Graph;
        public async Task<SyncBatch> FetchChangesAsync(MailSourceConfig config, string? state, CancellationToken ct)
        {
            await change();
            return new SyncBatch([new RemoteMessage(Id(), null, Now, null, null, "CV", null, false)], "{\"deltaLink\":\"old-mailbox\"}", false);
        }
        public Task<IReadOnlyList<RemoteAttachment>> ListAttachmentsAsync(MailSourceConfig config, string messageId, CancellationToken ct) => throw new NotSupportedException();
        public Task<Stream> OpenAttachmentAsync(MailSourceConfig config, string messageId, string attachmentId, CancellationToken ct) => throw new NotSupportedException();
        public Task<ConnectionTestResult> TestAsync(MailSourceConfig config, CancellationToken ct) => throw new NotSupportedException();
    }

    [Fact]
    public async Task A_settings_change_during_a_sync_drops_that_page()
    {
        var org = await _api.CreateOrgAsync();
        var source = await AddSourceAsync(org);
        var changing = new ChangingSource(() => _api.InScopeAsync(async sp =>
        {
            sp.GetRequiredService<ITenantContext>().SetTenant(org);
            return await sp.GetRequiredService<AppDbContext>().MailSources.Where(s => s.Id == source)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.ConfigVersion, s => s.ConfigVersion + 1).SetProperty(s => s.SyncState, (string?)null));
        }));
        await _api.InScopeAsync(async sp =>
        {
            sp.GetRequiredService<ITenantContext>().SetTenant(org);
            var syncer = ActivatorUtilities.CreateInstance<MailSyncer>(sp, (IEnumerable<IMailSource>)new IMailSource[] { changing });
            return await syncer.SyncAsync(source, default);
        });
        Assert.Empty(await MessagesAsync(org, source));
        Assert.Null((await SourceAsync(org, source)).SyncState);
    }

    // ---- connection tests and the admin API ------------------------------------------------------------

    private static object CreateBody(string name, string secret = FakeGraph.GoodSecret) => new
    {
        name, kind = "Graph", address = "cv@example.test", folder = "Inbox", mode = "Both",
        credentials = new { tenantId = FakeGraph.Tenant, clientId = FakeGraph.ClientId, clientSecret = secret },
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

    [Fact]
    public async Task Admins_add_test_and_enable_a_source_and_credentials_never_come_back()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);

        // Credentials need a recent step-up.
        var noStepUp = await admin.Client.PostAsync("/api/admin/mail-sources", CreateBody("Careers"));
        Assert.Equal("step_up_required", await TestClient.ProblemCodeAsync(noStepUp));
        await TestClient.EnsureAsync(await admin.Client.PostAsync("/api/auth/step-up", new { password = TestApi.Password, code = TestApi.CurrentCode(admin.Secret) }), HttpStatusCode.OK);

        var created = await admin.Client.PostJsonAsync("/api/admin/mail-sources", CreateBody("Careers"));
        var id = created.GetProperty("id").GetGuid();
        var raw = created.GetRawText();
        Assert.DoesNotContain(FakeGraph.GoodSecret, raw, StringComparison.Ordinal);
        Assert.StartsWith("Client secret", created.GetProperty("credentialSummary").GetString(), StringComparison.Ordinal);
        Assert.False(created.GetProperty("enabled").GetBoolean());

        // Enabling needs a successful test.
        var early = await admin.Client.PostAsync($"/api/admin/mail-sources/{id}/enable");
        Assert.Equal("test_required", await TestClient.ProblemCodeAsync(early));

        await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/admin/mail-sources/{id}/test"), HttpStatusCode.Accepted);
        await RunTestsAsync();
        var tested = await admin.Client.GetJsonAsync($"/api/admin/mail-sources/{id}");
        Assert.Equal("Succeeded", tested.GetProperty("testStatus").GetString());
        Assert.Contains("3 message", tested.GetProperty("testMessage").GetString(), StringComparison.Ordinal);

        var enabled = await admin.Client.PostJsonAsync($"/api/admin/mail-sources/{id}/enable");
        Assert.True(enabled.GetProperty("enabled").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, enabled.GetProperty("backfillBefore").ValueKind);

        // Changing the mailbox disables it and asks for a new test; the old position is dropped.
        var moved = await admin.Client.PutAsync($"/api/admin/mail-sources/{id}", new { name = "Careers", address = "jobs@example.test", folder = "Inbox", mode = "Both" });
        await TestClient.EnsureAsync(moved, HttpStatusCode.OK);
        var after = await admin.Client.GetJsonAsync($"/api/admin/mail-sources/{id}");
        Assert.False(after.GetProperty("enabled").GetBoolean());
        Assert.Equal("None", after.GetProperty("testStatus").GetString());

        // A wrong secret fails the test with a useful, secret-free message.
        await TestClient.EnsureAsync(await admin.Client.PutAsync($"/api/admin/mail-sources/{id}", new
        {
            name = "Careers", address = "jobs@example.test", folder = "Inbox", mode = "Both",
            credentials = new { tenantId = FakeGraph.Tenant, clientId = FakeGraph.ClientId, clientSecret = "not-the-secret" },
        }), HttpStatusCode.OK);
        await TestClient.EnsureAsync(await admin.Client.PostAsync($"/api/admin/mail-sources/{id}/test"), HttpStatusCode.Accepted);
        await RunTestsAsync();
        var failed = await admin.Client.GetJsonAsync($"/api/admin/mail-sources/{id}");
        Assert.Equal("Failed", failed.GetProperty("testStatus").GetString());
        Assert.DoesNotContain("not-the-secret", failed.GetRawText(), StringComparison.Ordinal);

        // Stored encrypted: the ciphertext does not contain the secret.
        var cipher = await _api.InScopeAsync(sp =>
        {
            sp.GetRequiredService<ITenantContext>().SetTenant(org);
            return sp.GetRequiredService<AppDbContext>().MailSources.Where(s => s.Id == id).Select(s => s.ConfigEncrypted).SingleAsync();
        });
        Assert.DoesNotContain("not-the-secret", System.Text.Encoding.UTF8.GetString(cipher), StringComparison.Ordinal);

        var audit = await _api.InScopeAsync(sp => sp.GetRequiredService<AppDbContext>().AuditLog.AsNoTracking()
            .Where(a => a.EntityId == id.ToString()).Select(a => a.Action).ToListAsync());
        Assert.Contains(AuditActions.MailSourceCreated, audit);
        Assert.Contains(AuditActions.MailSourceEnabled, audit);
        Assert.Contains(AuditActions.MailSourceCredentialsChanged, audit);
    }

    [Fact]
    public async Task Pointing_a_source_at_another_mailbox_needs_step_up()
    {
        var org = await _api.CreateOrgAsync();
        var source = await AddSourceAsync(org);
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var moved = await admin.Client.PutAsync($"/api/admin/mail-sources/{source}", new { name = "CVs", address = "ceo@example.test", folder = "Inbox", mode = "Both" });
        Assert.Equal("step_up_required", await TestClient.ProblemCodeAsync(moved));
        // A rename alone does not.
        await TestClient.EnsureAsync(await admin.Client.PutAsync($"/api/admin/mail-sources/{source}", new { name = "CVs 2", address = "cv@example.test", folder = "Inbox", mode = "Both" }), HttpStatusCode.OK);
    }

    [Fact]
    public async Task Only_graph_sources_can_be_created_and_only_admins_manage_sources()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        await TestClient.EnsureAsync(await admin.Client.PostAsync("/api/auth/step-up", new { password = TestApi.Password, code = TestApi.CurrentCode(admin.Secret) }), HttpStatusCode.OK);
        var imap = await admin.Client.PostAsync("/api/admin/mail-sources", new
        {
            name = "IMAP", kind = "Imap", address = "cv@example.test", folder = "Inbox", mode = "Both",
            credentials = new { tenantId = FakeGraph.Tenant, clientId = FakeGraph.ClientId, clientSecret = "x" },
        });
        Assert.Equal(HttpStatusCode.BadRequest, imap.StatusCode);

        var recruiter = await _api.CreateUserAsync(org, Roles.Recruiter);
        Assert.Equal(HttpStatusCode.Forbidden, (await recruiter.Client.GetAsync("/api/admin/mail-sources")).StatusCode);
    }

    [Fact]
    public async Task Sources_and_messages_of_another_organization_are_invisible()
    {
        var orgA = await _api.CreateOrgAsync();
        var orgB = await _api.CreateOrgAsync();
        var sourceA = await AddSourceAsync(orgA);
        var adminB = await _api.CreateUserAsync(orgB, Roles.Admin);
        Assert.Equal(HttpStatusCode.NotFound, (await adminB.Client.GetAsync($"/api/admin/mail-sources/{sourceA}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await adminB.Client.GetAsync($"/api/admin/mail-sources/{sourceA}/messages")).StatusCode);
        Assert.Empty((await adminB.Client.GetJsonAsync("/api/admin/mail-sources")).EnumerateArray());
    }

    [Fact]
    public async Task Ciphertext_copied_to_another_source_does_not_decrypt()
    {
        var org = await _api.CreateOrgAsync();
        var a = await AddSourceAsync(org, "A");
        var b = await AddSourceAsync(org, "B");
        await _api.InScopeAsync(async sp =>
        {
            sp.GetRequiredService<ITenantContext>().SetTenant(org);
            var db = sp.GetRequiredService<AppDbContext>();
            var cipher = await db.MailSources.Where(s => s.Id == a).Select(s => s.ConfigEncrypted).SingleAsync();
            var target = await db.MailSources.SingleAsync(s => s.Id == b);
            Assert.Throws<MailSourceException>(() => sp.GetRequiredService<MailSourceSecrets>().Unprotect(org, target.Id, cipher));
            return 0;
        });
    }

    public void Dispose()
    {
        _api.Dispose();
        _graph.Dispose();
    }
}
