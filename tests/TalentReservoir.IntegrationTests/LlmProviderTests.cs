using System.Net.Http.Json;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Application.Llm;
using TalentReservoir.Domain.Ai;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Llm;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Pipeline;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace TalentReservoir.IntegrationTests;

/// <summary>Phase 6: the two provider clients against a fake HTTP server, the router with fallback, the gateway, Admin → AI.</summary>
[Collection(PostgresGroup.Name)]
public sealed class LlmProviderTests : IDisposable
{
    private const string ApiKey = "test-key-123";
    private readonly WireMockServer _server;
    private readonly TestApi _api;

    public LlmProviderTests(PostgresFixture pg) : this(pg, WireMockServer.Start()) { }

    // The fake provider runs on this machine: the server owner's list allows it (ADR 0030), as an office model server would be.
    private LlmProviderTests(PostgresFixture pg, WireMockServer server)
    {
        _server = server;
        _api = new(pg, services: s => s.AddLlm(), llmPrivateHosts: $"localhost:{server.Port},127.0.0.1:{server.Port},192.0.2.10:8000");
    }

    public void Dispose()
    {
        _server.Dispose();
        _api.Dispose();
    }

    private static string Extraction => """
        {"language_of_cv":"en","headline":"Engineer","summary":"s","target_roles":[],"total_years_experience":null,"location":{"city":null,"country":null},
         "experience":[],"education":[],"skills":[],"languages":[],"certifications":[]}
        """;

    private static object GeminiBody(string text) => new
    {
        candidates = new[] { new { content = new { parts = new[] { new { text } } }, finishReason = "STOP" } },
        usageMetadata = new { promptTokenCount = 1200, candidatesTokenCount = 300 },
        modelVersion = "gemini-test-001",
    };

    private static object OpenAiBody(string content) => new
    {
        model = "gpt-test", choices = new[] { new { message = new { role = "assistant", content } } },
        usage = new { prompt_tokens = 1000, completion_tokens = 200 },
    };

    private LlmEndpoint Endpoint(string key = "p", LlmDataPolicy policy = LlmDataPolicy.NoTraining) =>
        new(Guid.NewGuid(), key, new Uri(_server.Url + "/"), "model-x", ApiKey, policy, 100, 1_000_000, 0.10m, 0.40m, new SchemaSupport(false, true));

    private static LlmJsonRequest LlmRequest(string schema = "cv_extraction.v1") => new(LlmPurpose.Extraction, schema, "extraction.v1", "rules", "<cv>text</cv>");

    [Fact]
    public async Task Gemini_batch_mode_sends_keyed_inline_requests_and_reads_answers_at_half_price()
    {
        _server.Given(Request.Create().WithPath("/v1beta/models/model-x:batchGenerateContent").UsingPost().WithHeader("x-goog-api-key", ApiKey))
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(new { name = "batches/abc123", metadata = new { state = "BATCH_STATE_PENDING" } }));
        using var http = new HttpClient();
        var gemini = new GeminiProvider(http, Endpoint(), new LlmRateLimiter());
        var handle = await gemini.SubmitBatchAsync([new BatchRequest("item-1", LlmRequest()), new BatchRequest("item-2", LlmRequest())], default);
        Assert.Equal("batches/abc123", handle.Id);
        var sent = JsonNode.Parse(_server.LogEntries.Single().RequestMessage!.Body!)!;
        var requests = sent["batch"]!["input_config"]!["requests"]!["requests"]!.AsArray();
        Assert.Equal(["item-1", "item-2"], requests.Select(r => r!["metadata"]!["key"]!.GetValue<string>()));
        Assert.Equal("application/json", requests[0]!["request"]!["generationConfig"]!["responseMimeType"]!.GetValue<string>());
        Assert.DoesNotContain(ApiKey, sent.ToJsonString(), StringComparison.Ordinal);

        // Still running, in either naming.
        _server.Given(Request.Create().WithPath("/v1beta/batches/abc123").UsingGet().WithHeader("x-goog-api-key", ApiKey))
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(new { name = "batches/abc123", metadata = new { state = "JOB_STATE_RUNNING" } }));
        Assert.Equal(BatchState.Running, (await gemini.PollBatchAsync(handle, default)).State);

        // Done: answers come back keyed, in any order; one blocked answer is an error for that item only.
        _server.ResetMappings();
        _server.Given(Request.Create().WithPath("/v1beta/batches/abc123").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(new
            {
                name = "batches/abc123", done = true, metadata = new { state = "BATCH_STATE_SUCCEEDED" },
                response = new
                {
                    inlinedResponses = new
                    {
                        inlinedResponses = new object[]
                        {
                            new { response = new { candidates = Array.Empty<object>(), usageMetadata = new { promptTokenCount = 10 } }, metadata = new { key = "item-2" } },
                            new { response = GeminiBody(Extraction), metadata = new { key = "item-1" } },
                        },
                    },
                },
            }));
        var done = await gemini.PollBatchAsync(handle, default);
        Assert.Equal(BatchState.Succeeded, done.State);
        var one = Assert.Single(done.Results, r => r.Key == "item-1");
        Assert.Equal(0.00012m, one.Result!.CostUsd); // half of 0.00024
        Assert.Equal("Engineer", one.Result.Value.GetProperty("headline").GetString());
        var two = Assert.Single(done.Results, r => r.Key == "item-2");
        Assert.Null(two.Result);
        Assert.Equal(10, two.InputTokens);

        // A failed batch, and a handle that is not a batch name, never reach the provider as a path.
        _server.Given(Request.Create().WithPath("/v1beta/batches/gone").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(new { name = "batches/gone", metadata = new { state = "BATCH_STATE_EXPIRED" } }));
        var expired = await gemini.PollBatchAsync(new BatchHandle("p", "batches/gone"), default);
        Assert.Equal((BatchState.Failed, "The batch ended as BATCH_STATE_EXPIRED."), (expired.State, expired.Error));
        await Assert.ThrowsAsync<ArgumentException>(() => gemini.PollBatchAsync(new BatchHandle("p", "../models/x"), default));
        await Assert.ThrowsAsync<NotSupportedException>(() => new OpenAiCompatibleProvider(http, Endpoint(), new LlmRateLimiter()).SubmitBatchAsync([], default));
    }

    [Fact]
    public async Task Gemini_thinking_tokens_are_counted_and_priced_as_output()
    {
        // Google bills thoughtsTokenCount at the output price; it is not part of candidatesTokenCount.
        _server.Given(Request.Create().WithPath("/v1beta/models/model-x:generateContent").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(new
            {
                candidates = new[] { new { content = new { parts = new[] { new { text = Extraction } } }, finishReason = "STOP" } },
                usageMetadata = new { promptTokenCount = 1200, candidatesTokenCount = 300, thoughtsTokenCount = 200 },
                modelVersion = "gemini-test-001",
            }));
        using var http = new HttpClient();
        var result = await new GeminiProvider(http, Endpoint(), new LlmRateLimiter()).CompleteJsonAsync<JsonElement>(LlmRequest(), default);
        Assert.Equal((1200, 500), (result.InputTokens, result.OutputTokens));
        Assert.Equal(0.00032m, result.CostUsd); // 1200 x 0.10 + 500 x 0.40, per million
    }

    [Fact]
    public async Task Gemini_gets_the_translated_schema_and_the_key_in_a_header()
    {
        _server.Given(Request.Create().WithPath("/v1beta/models/model-x:generateContent").UsingPost().WithHeader("x-goog-api-key", ApiKey))
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(GeminiBody(Extraction)));
        using var http = new HttpClient();
        var result = await new GeminiProvider(http, Endpoint(), new LlmRateLimiter()).CompleteJsonAsync<JsonElement>(LlmRequest(), default);

        Assert.Equal(("gemini-test-001", 1200, 300), (result.Model, result.InputTokens, result.OutputTokens));
        Assert.Equal(0.00024m, result.CostUsd);
        var sent = JsonNode.Parse(_server.LogEntries.Single().RequestMessage!.Body!)!;
        Assert.Equal("application/json", sent["generationConfig"]!["responseMimeType"]!.GetValue<string>());
        Assert.Equal(0, sent["generationConfig"]!["temperature"]!.GetValue<int>());
        Assert.DoesNotContain("additionalProperties", sent["generationConfig"]!["responseSchema"]!.ToJsonString(), StringComparison.Ordinal);
        Assert.Equal("rules", sent["systemInstruction"]!["parts"]![0]!["text"]!.GetValue<string>());
        Assert.DoesNotContain(ApiKey, _server.LogEntries.Single().RequestMessage!.Url!, StringComparison.Ordinal); // never in the URL
    }

    [Fact]
    public async Task Openai_compatible_endpoints_get_a_strict_json_schema_and_a_bearer_token()
    {
        _server.Given(Request.Create().WithPath("/chat/completions").UsingPost().WithHeader("Authorization", "Bearer " + ApiKey))
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(OpenAiBody(Extraction)));
        using var http = new HttpClient();
        var result = await new OpenAiCompatibleProvider(http, Endpoint(), new LlmRateLimiter()).CompleteJsonAsync<JsonElement>(LlmRequest(), default);
        Assert.Equal(("gpt-test", 1000, 200), (result.Model, result.InputTokens, result.OutputTokens));
        var format = JsonNode.Parse(_server.LogEntries.Single().RequestMessage!.Body!)!["response_format"]!;
        Assert.Equal(("json_schema", true), (format["type"]!.GetValue<string>(), format["json_schema"]!["strict"]!.GetValue<bool>()));
    }

    [Fact]
    public async Task Extra_request_settings_are_added_to_the_body_or_to_geminis_generation_config()
    {
        _server.Given(Request.Create().WithPath("/chat/completions").UsingPost()).RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(OpenAiBody(Extraction)));
        _server.Given(Request.Create().WithPath("/v1beta/models/model-x:generateContent").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(GeminiBody(Extraction)));
        using var http = new HttpClient();
        var openAi = Endpoint() with { ExtraRequestJson = """{"max_tokens":8192,"chat_template_kwargs":{"enable_thinking":false},"temperature":0.2}""" };
        await new OpenAiCompatibleProvider(http, openAi, new LlmRateLimiter()).CompleteJsonAsync<JsonElement>(LlmRequest(), default);
        var sent = JsonNode.Parse(_server.LogEntries[^1].RequestMessage!.Body!)!;
        Assert.Equal((8192, false, 0.2), (sent["max_tokens"]!.GetValue<int>(), sent["chat_template_kwargs"]!["enable_thinking"]!.GetValue<bool>(), sent["temperature"]!.GetValue<double>()));
        Assert.Equal("json_schema", sent["response_format"]!["type"]!.GetValue<string>()); // ours stays

        var gemini = Endpoint() with { ExtraRequestJson = """{"thinkingConfig":{"thinkingBudget":0}}""" };
        await new GeminiProvider(http, gemini, new LlmRateLimiter()).CompleteJsonAsync<JsonElement>(LlmRequest(), default);
        var config = JsonNode.Parse(_server.LogEntries[^1].RequestMessage!.Body!)!["generationConfig"]!;
        Assert.Equal(0, config["thinkingConfig"]!["thinkingBudget"]!.GetValue<int>());
        Assert.Equal("application/json", config["responseMimeType"]!.GetValue<string>());
    }

    [Theory]
    [InlineData("GenerateRequestsPerDayPerProjectPerModel-FreeTier", "0", "this model has no quota on this key (limit 0, model gemini-x-flash)")]
    [InlineData("GenerateRequestsPerDayPerProjectPerModel-FreeTier", "250", "the daily quota is used up (GenerateRequestsPerDayPerProjectPerModel-FreeTier, limit 250)")]
    [InlineData("GenerateRequestsPerMinutePerProjectPerModel-FreeTier", "10", "(GenerateRequestsPerMinutePerProjectPerModel-FreeTier, limit 10)")]
    public async Task A_429_explains_which_quota_from_structured_fields_only(string quotaId, string limit, string expected)
    {
        var body = new
        {
            error = new
            {
                code = 429, status = "RESOURCE_EXHAUSTED", message = "Quota exceeded <cv>secret</cv>",
                details = new object[]
                {
                    new Dictionary<string, object>
                    {
                        ["@type"] = "type.googleapis.com/google.rpc.QuotaFailure",
                        ["violations"] = new[] { new Dictionary<string, object> { ["quotaId"] = quotaId, ["quotaValue"] = limit, ["quotaDimensions"] = new { model = "gemini-x-flash" } } },
                    },
                    new Dictionary<string, object> { ["@type"] = "type.googleapis.com/google.rpc.RetryInfo", ["retryDelay"] = "37s" },
                },
            },
        };
        _server.Given(Request.Create().UsingPost()).RespondWith(Response.Create().WithStatusCode(429).WithBodyAsJson(body));
        using var http = new HttpClient();
        var e = await Assert.ThrowsAsync<LlmUnavailableException>(() => new GeminiProvider(http, Endpoint("g"), new LlmRateLimiter()).CompleteJsonAsync<JsonElement>(LlmRequest(), default));
        Assert.Contains(expected, e.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", e.Message, StringComparison.Ordinal); // free text is never used
        Assert.Equal(TimeSpan.FromSeconds(37), e.RetryAfter);
    }

    [Fact]
    public async Task A_503_says_the_provider_is_overloaded_not_that_the_app_failed()
    {
        _server.Given(Request.Create().UsingPost()).RespondWith(Response.Create().WithStatusCode(503));
        using var http = new HttpClient();
        var e = await Assert.ThrowsAsync<LlmUnavailableException>(() => new OpenAiCompatibleProvider(http, Endpoint("busy"), new LlmRateLimiter()).CompleteJsonAsync<JsonElement>(LlmRequest(), default));
        Assert.Equal("busy is overloaded or down for the moment (HTTP 503). This is on the provider's side; try again later.", e.Message);
    }

    [Theory]
    [InlineData(429, typeof(LlmUnavailableException))]
    [InlineData(503, typeof(LlmUnavailableException))]
    [InlineData(401, typeof(LlmProviderConfigException))]
    [InlineData(400, typeof(LlmProviderException))]
    public async Task Http_errors_map_to_wait_or_needs_an_admin(int status, Type expected)
    {
        _server.Given(Request.Create().UsingPost())
            .RespondWith(Response.Create().WithStatusCode(status).WithHeader("Retry-After", "42").WithBody("""{"error":"echo of the prompt <cv>secret</cv>"}"""));
        using var http = new HttpClient();
        var e = await Assert.ThrowsAnyAsync<Exception>(() => new GeminiProvider(http, Endpoint(), new LlmRateLimiter()).CompleteJsonAsync<JsonElement>(LlmRequest(), default));
        Assert.IsType(expected, e);
        Assert.DoesNotContain("secret", e.Message, StringComparison.Ordinal); // provider bodies are never surfaced
        if (status == 429) Assert.Equal(TimeSpan.FromSeconds(42), ((LlmUnavailableException)e).RetryAfter);
    }

    [Fact]
    public async Task A_blocked_answer_is_invalid_output_not_an_outage()
    {
        _server.Given(Request.Create().UsingPost()).RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(new
        {
            candidates = new[] { new { finishReason = "SAFETY" } }, usageMetadata = new { promptTokenCount = 10, candidatesTokenCount = 0 },
        }));
        using var http = new HttpClient();
        await Assert.ThrowsAsync<LlmInvalidOutputException>(() => new GeminiProvider(http, Endpoint(), new LlmRateLimiter()).CompleteJsonAsync<JsonElement>(LlmRequest(), default));
    }

    // ---- DB-backed: router, gateway, admin --------------------------------------------------------

    private Task<T> InOrgAsync<T>(Guid org, Func<AppDbContext, IServiceProvider, Task<T>> query) => _api.InScopeAsync(sp =>
    {
        sp.GetRequiredService<ITenantContext>().SetTenant(org);
        return query(sp.GetRequiredService<AppDbContext>(), sp);
    });

    private Task<Guid> ProviderAsync(Guid org, string key, string path, LlmProviderKind kind = LlmProviderKind.OpenAiCompatible,
        LlmProviderDataPolicy policy = LlmProviderDataPolicy.NoTraining) => InOrgAsync(org, async (db, sp) =>
    {
        var p = new LlmProviderConfig
        {
            Id = Guid.CreateVersion7(), OrgId = org, Key = key, Kind = kind, BaseUrl = _server.Url + path, Model = "m", Rpm = 100, Tpm = 1_000_000,
            CostInPer1M = 1, CostOutPer1M = 1, DataPolicy = policy,
        };
        p.ApiKeyEncrypted = sp.GetRequiredService<LlmSecrets>().Protect(org, p.Id, ApiKey);
        db.LlmProviders.Add(p);
        await db.SaveChangesAsync();
        return p.Id;
    });

    private Task<int> RouteAsync(Guid org, Guid provider, Guid? fallback = null) => InOrgAsync(org, async (db, _) =>
    {
        db.LlmRoutes.Add(new LlmRoute { OrgId = org, Purpose = LlmPurpose.Extraction, ProviderId = provider, FallbackProviderId = fallback });
        return await db.SaveChangesAsync();
    });

    [Fact]
    public async Task The_router_falls_back_when_the_primary_is_down_and_reports_the_stricter_policy()
    {
        var org = await _api.CreateOrgAsync();
        _server.Given(Request.Create().WithPath("/down/chat/completions").UsingPost()).RespondWith(Response.Create().WithStatusCode(503));
        _server.Given(Request.Create().WithPath("/up/chat/completions").UsingPost()).RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(OpenAiBody(Extraction)));
        await RouteAsync(org, await ProviderAsync(org, "primary", "/down"), await ProviderAsync(org, "backup", "/up", policy: LlmProviderDataPolicy.TrainingAllowed));

        var (policy, answer) = await InOrgAsync(org, async (_, sp) =>
        {
            var provider = (await sp.GetRequiredService<ILlmProviderRouter>().ProviderForAsync(LlmPurpose.Extraction, default))!;
            var a = await sp.GetRequiredService<LlmGateway>().CompleteAsync(provider, LlmRequest(), false, "h", default);
            return (provider.DataPolicy, a);
        });
        Assert.Equal(LlmDataPolicy.TrainingAllowed, policy);
        Assert.Equal("backup", answer.ProviderKey);
        var usage = await InOrgAsync(org, (db, _) => db.LlmUsage.AsNoTracking().SingleAsync());
        Assert.Equal(("backup", 1000, 200, 0.0012m, true), (usage.ProviderKey, usage.InputTokens, usage.OutputTokens, usage.CostUsd, usage.Valid));
        Assert.Null(await InOrgAsync(org, (_, sp) => sp.GetRequiredService<ILlmProviderRouter>().ProviderForAsync(LlmPurpose.Scoring, default)));
    }

    [Fact]
    public async Task One_repair_fixes_an_invalid_answer()
    {
        var org = await _api.CreateOrgAsync();
        _server.Given(Request.Create().WithPath("/r/chat/completions").UsingPost()).InScenario("repair").WillSetStateTo("second")
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(OpenAiBody("""{"headline":"missing everything else"}""")));
        _server.Given(Request.Create().WithPath("/r/chat/completions").UsingPost()).InScenario("repair").WhenStateIs("second")
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(OpenAiBody(Extraction)));
        await RouteAsync(org, await ProviderAsync(org, "r", "/r"));
        var answer = await InOrgAsync(org, async (_, sp) =>
            await sp.GetRequiredService<LlmGateway>().CompleteAsync((await sp.GetRequiredService<ILlmProviderRouter>().ProviderForAsync(LlmPurpose.Extraction, default))!, LlmRequest(), false, "h", default));
        Assert.True(answer.Repaired);
        Assert.Contains("missing everything else", _server.LogEntries[^1].RequestMessage!.Body!, StringComparison.Ordinal);
        var usage = await InOrgAsync(org, (db, _) => db.LlmUsage.AsNoTracking().OrderBy(u => u.Id).Select(u => new { u.Repair, u.Valid }).ToListAsync());
        Assert.Equal([new { Repair = false, Valid = false }, new { Repair = true, Valid = true }], usage);
    }

    [Fact]
    public async Task At_the_monthly_cap_backlog_work_waits_and_live_mail_continues()
    {
        var org = await _api.CreateOrgAsync();
        await InOrgAsync(org, async (db, _) =>
        {
            var o = await db.Organizations.SingleAsync(x => x.Id == org);
            o.SettingsJson = (OrgSettings.FromJson(o.SettingsJson) with { AiMonthlyBudgetUsd = 5 }).ToJson();
            db.LlmUsage.Add(new LlmUsage { ProviderKey = "p", Model = "m", Purpose = "extraction", CostUsd = 5.01m, At = DateTimeOffset.UtcNow, Valid = true });
            return await db.SaveChangesAsync();
        });
        var e = await Assert.ThrowsAsync<LlmBudgetExceededException>(() => InOrgAsync(org, async (_, sp) =>
        {
            await sp.GetRequiredService<LlmGateway>().CheckBudgetAsync(backlog: true, default);
            return 0;
        }));
        Assert.True(e.Until > TimeSpan.Zero && LlmGateway.WaitFor(e) <= TimeSpan.FromHours(6));
        await InOrgAsync(org, async (_, sp) =>
        {
            await sp.GetRequiredService<LlmGateway>().CheckBudgetAsync(backlog: false, default);
            return 0;
        });
    }

    [Fact]
    public async Task Admin_configures_providers_routes_and_budget_and_never_sees_the_key_again()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        var body = new
        {
            key = "gemini-main", kind = "Gemini", baseUrl = "https://generativelanguage.example.test", model = "gemini-x", apiKey = "AIza-secret-value",
            dataPolicy = "NoTraining", rpm = 60, tpm = 1_000_000, costInPer1M = 0.1, costOutPer1M = 0.4, enabled = true, supportsPattern = false, supportsLengthLimits = true,
        };
        // Changing where CV text goes needs a recent re-authentication.
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.Client.PostAsync("/api/admin/ai/providers", body)).StatusCode);
        await TestClient.EnsureAsync(await admin.Client.PostAsync("/api/auth/step-up", new { password = TestApi.Password, code = TestApi.CurrentCode(admin.Secret) }), HttpStatusCode.OK);
        var created = await admin.Client.PostAsync("/api/admin/ai/providers", body);
        await TestClient.EnsureAsync(created, HttpStatusCode.Created);
        var text = await created.Content.ReadAsStringAsync();
        Assert.DoesNotContain("AIza-secret-value", text, StringComparison.Ordinal);
        var id = JsonElement.Parse(text).GetProperty("id").GetGuid();
        var stored = await InOrgAsync(org, (db, _) => db.LlmProviders.AsNoTracking().SingleAsync());
        Assert.DoesNotContain("AIza", System.Text.Encoding.UTF8.GetString(stored.ApiKeyEncrypted!), StringComparison.Ordinal);

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync("/api/admin/ai/providers", body with { })).StatusCode); // same key
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync("/api/admin/ai/providers", new
        {
            key = "plain", kind = "OpenAiCompatible", baseUrl = "http://insecure.example.test", model = "m", apiKey = "k", dataPolicy = "NoTraining",
            rpm = 1, tpm = 1000, costInPer1M = 0, costOutPer1M = 0, enabled = true, supportsPattern = false, supportsLengthLimits = true,
        })).StatusCode);

        // A model server on the LAN: refused unless the server owner lists it; then plain http is allowed for it only.
        object Local(string key, string url) => new
        {
            key, kind = "OpenAiCompatible", baseUrl = url, model = "llama3.2:latest", apiKey = "k", dataPolicy = "NoTraining",
            rpm = 60, tpm = 100_000, costInPer1M = 0, costOutPer1M = 0, enabled = true, supportsPattern = false, supportsLengthLimits = true,
        };
        var refused = await admin.Client.PostAsync("/api/admin/ai/providers", Local("lan-other", "http://10.0.0.5:8000/v1"));
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("TALENT_RESERVOIR_LLM_PRIVATE_HOSTS", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync("/api/admin/ai/providers", Local("lan-port", "http://192.0.2.10:9000/v1"))).StatusCode);
        await TestClient.EnsureAsync(await admin.Client.PostAsync("/api/admin/ai/providers", Local("lan", "http://192.0.2.10:8000/v1")), HttpStatusCode.Created);

        await TestClient.EnsureAsync(await admin.Client.PutAsync("/api/admin/ai/routes", new { routes = new[] { new { purpose = "extraction", providerId = id } } }), HttpStatusCode.OK);
        await TestClient.EnsureAsync(await admin.Client.PutAsync("/api/admin/ai/settings", new { monthlyBudgetUsd = 25, strictRedaction = true }), HttpStatusCode.OK);
        var test = await admin.Client.PostAsync($"/api/admin/ai/providers/{id}/test");
        await TestClient.EnsureAsync(test, HttpStatusCode.Accepted);
        Assert.Equal(1, await InOrgAsync(org, (db, _) => db.PipelineJobs.CountAsync(j => j.Kind == PipelineKinds.LlmProviderTest && j.EntityId == id)));

        var overview = await admin.Client.GetJsonAsync("/api/admin/ai");
        Assert.Equal(25, overview.GetProperty("settings").GetProperty("monthlyBudgetUsd").GetDecimal());
        Assert.True(overview.GetProperty("providers").EnumerateArray().Single(p => p.GetProperty("key").GetString() == "gemini-main").GetProperty("hasApiKey").GetBoolean());
        Assert.Equal("extraction", overview.GetProperty("routes")[0].GetProperty("purpose").GetString());
        Assert.DoesNotContain("AIza", overview.GetRawText(), StringComparison.Ordinal);
        var actions = await InOrgAsync(org, (db, _) => db.AuditLog.Select(a => a.Action).ToListAsync());
        Assert.Contains(AuditActions.AiProviderCreated, actions);
        Assert.Contains(AuditActions.AiRoutesChanged, actions);
        Assert.Contains(AuditActions.AiSettingsChanged, actions);

        var recruiter = await _api.CreateUserAsync(org, Roles.Recruiter);
        Assert.Equal(HttpStatusCode.Forbidden, (await recruiter.Client.GetAsync("/api/admin/ai")).StatusCode);
    }

    [Fact]
    public async Task A_provider_is_deleted_only_when_no_route_uses_it_and_extra_settings_are_checked()
    {
        var org = await _api.CreateOrgAsync();
        var admin = await _api.CreateUserAsync(org, Roles.Admin);
        await TestClient.EnsureAsync(await admin.Client.PostAsync("/api/auth/step-up", new { password = TestApi.Password, code = TestApi.CurrentCode(admin.Secret) }), HttpStatusCode.OK);
        object Body(string key, string? extra) => new
        {
            key, kind = "OpenAiCompatible", baseUrl = "https://integrate.example.test/v1", model = "vendor/model-x", apiKey = "k-123", dataPolicy = "NoTraining",
            rpm = 60, tpm = 100_000, costInPer1M = 0, costOutPer1M = 0, enabled = true, supportsPattern = false, supportsLengthLimits = true, extraRequestJson = extra,
        };
        // Sample code often carries settings that are ours: refused by name.
        var refused = await admin.Client.PostAsync("/api/admin/ai/providers", Body("nv", """{"stream":true,"prompt":"","max_tokens":65536}"""));
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
        Assert.Contains("Not allowed here: stream, prompt", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.Client.PostAsync("/api/admin/ai/providers", Body("nv", "[1,2]"))).StatusCode);

        var created = await admin.Client.PostAsync("/api/admin/ai/providers", Body("nv", """{ "max_tokens": 16384, "reasoning_budget": 4096 }"""));
        await TestClient.EnsureAsync(created, HttpStatusCode.Created);
        var provider = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("""{"max_tokens":16384,"reasoning_budget":4096}""", provider.GetProperty("extraRequestJson").GetString());
        var id = provider.GetProperty("id").GetGuid();

        // Routed: refused with the reason. Unrouted: gone, key and all, and audited.
        await TestClient.EnsureAsync(await admin.Client.PutAsync("/api/admin/ai/routes", new { routes = new[] { new { purpose = "extraction", providerId = id } } }), HttpStatusCode.OK);
        var inUse = await admin.Client.DeleteAsync($"/api/admin/ai/providers/{id}");
        Assert.Equal(HttpStatusCode.Conflict, inUse.StatusCode);
        Assert.Contains("extraction", await inUse.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        await TestClient.EnsureAsync(await admin.Client.PutAsync("/api/admin/ai/routes", new { routes = Array.Empty<object>() }), HttpStatusCode.OK);
        await TestClient.EnsureAsync(await admin.Client.DeleteAsync($"/api/admin/ai/providers/{id}"), HttpStatusCode.NoContent);
        Assert.False(await InOrgAsync(org, (db, _) => db.LlmProviders.AnyAsync()));
        Assert.True(await InOrgAsync(org, (db, _) => db.AuditLog.AnyAsync(a => a.Action == AuditActions.AiProviderDeleted)));

        var recruiter = await _api.CreateUserAsync(org, Roles.Recruiter);
        Assert.Equal(HttpStatusCode.Forbidden, (await recruiter.Client.DeleteAsync($"/api/admin/ai/providers/{Guid.NewGuid()}")).StatusCode);
    }

    [Fact]
    public async Task The_provider_test_runs_in_the_worker_and_records_the_result()
    {
        var org = await _api.CreateOrgAsync();
        _server.Given(Request.Create().WithPath("/t/chat/completions").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(OpenAiBody("""{"ok":true,"note":null}""")));
        var id = await ProviderAsync(org, "t", "/t");
        await InOrgAsync(org, async (db, sp) =>
        {
            await db.LlmProviders.Where(p => p.Id == id).ExecuteUpdateAsync(u => u.SetProperty(p => p.TestStatus, LlmProviderTestStatus.Requested));
            return await ActivatorUtilities.CreateInstance<LlmProviderTestStage>(sp).RunAsync(id, 0, default);
        });
        var p = await InOrgAsync(org, (db, _) => db.LlmProviders.AsNoTracking().SingleAsync());
        Assert.Equal(LlmProviderTestStatus.Succeeded, p.TestStatus);
        Assert.Contains("gpt-test", p.TestMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Health_reports_a_routed_provider_whose_test_failed()
    {
        var org = await _api.CreateOrgAsync();
        var id = await ProviderAsync(org, "broken", "/broken");
        await RouteAsync(org, id);
        await InOrgAsync(org, (db, _) => db.LlmProviders.Where(p => p.Id == id).ExecuteUpdateAsync(u => u.SetProperty(p => p.TestStatus, LlmProviderTestStatus.Failed)));
        var health = await _api.InScopeAsync(sp => TalentReservoir.Infrastructure.Health.LlmHealth.CheckAsync(sp.GetRequiredService<AppDbContext>(), DateTimeOffset.UtcNow, default));
        Assert.Equal(Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Degraded, health.Status);
        Assert.Contains("failed its last test", health.Description, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Redirects_are_not_followed_so_the_key_never_leaves_for_another_host()
    {
        _server.Given(Request.Create().UsingPost()).RespondWith(Response.Create().WithStatusCode(308).WithHeader("Location", "https://elsewhere.example.test/x"));
        var http = _api.Factory.Services.GetRequiredService<IHttpClientFactory>().CreateClient(LlmProviderRouter.HttpClientName);
        var e = await Assert.ThrowsAsync<LlmProviderConfigException>(() =>
            new GeminiProvider(http, Endpoint(), new LlmRateLimiter()).CompleteJsonAsync<JsonElement>(LlmRequest(), default));
        Assert.Contains("redirects", e.Message, StringComparison.Ordinal);
        Assert.Single(_server.LogEntries);
    }

    [Fact]
    public async Task A_primary_that_cannot_be_built_falls_back_and_a_bad_key_makes_work_wait()
    {
        var org = await _api.CreateOrgAsync();
        _server.Given(Request.Create().WithPath("/ok/chat/completions").UsingPost()).RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(OpenAiBody(Extraction)));
        var primary = await ProviderAsync(org, "nokey", "/never");
        await InOrgAsync(org, (db, _) => db.LlmProviders.Where(p => p.Id == primary).ExecuteUpdateAsync(u => u.SetProperty(p => p.ApiKeyEncrypted, (byte[]?)null)));
        await RouteAsync(org, primary, await ProviderAsync(org, "ok", "/ok"));
        var key = await InOrgAsync(org, async (_, sp) => (await sp.GetRequiredService<ILlmProviderRouter>().ProviderForAsync(LlmPurpose.Extraction, default))!.Id);
        Assert.Equal("ok", key);
        Assert.Equal(TimeSpan.FromHours(1), LlmGateway.WaitFor(new LlmProviderConfigException("bad key")));
    }
}
