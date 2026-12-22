using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using TalentReservoir.Application.Llm;

namespace TalentReservoir.Infrastructure.Llm;

/// <summary>Everything a provider client needs, the API key decrypted (Worker only, never logged).</summary>
public sealed record LlmEndpoint(
    Guid? Id, string Key, Uri BaseUrl, string Model, string ApiKey, LlmDataPolicy DataPolicy, int Rpm, int Tpm,
    decimal CostInPer1M, decimal CostOutPer1M, SchemaSupport Support, string? ExtraRequestJson = null)
{
    /// <summary>The Admin's extra request settings (validated when saved), or null.</summary>
    public System.Text.Json.Nodes.JsonObject? Extras => Domain.Ai.ExtraRequestSettings.Parse(ExtraRequestJson);

    public override string ToString() => $"LlmEndpoint {{ Key = {Key}, Model = {Model} }}"; // no key
}

/// <summary>Shared HTTP handling for both provider kinds: limits, status codes, token accounting.</summary>
public abstract class HttpLlmProvider(HttpClient http, LlmEndpoint endpoint, LlmRateLimiter limiter) : ILlmProvider
{
    public const int MaxResponseChars = 400_000;
    protected static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    protected LlmEndpoint Endpoint { get; } = endpoint;
    public string Id => Endpoint.Key;
    public LlmDataPolicy DataPolicy => Endpoint.DataPolicy;
    protected abstract SchemaDialect Dialect { get; }

    public async Task<LlmResult<T>> CompleteJsonAsync<T>(LlmJsonRequest request, CancellationToken ct)
    {
        var schema = SchemaLibrary.For(request.SchemaName, Dialect, Endpoint.Support);
        var estimate = (request.SystemPrompt.Length + request.Input.Length) / 3 + 2_000;
        var reservation = await limiter.AcquireAsync(Endpoint.Id ?? Guid.Empty, Endpoint.Key, Endpoint.Rpm, Endpoint.Tpm, estimate, ct);

        using var message = BuildRequest(request, schema.Schema);
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException e) when (Refused(e) is { } refused)
        {
            throw new LlmProviderConfigException($"{Endpoint.Key}: {refused.Message}", refused); // a setting to fix, not an outage
        }
        catch (HttpRequestException e)
        {
            throw new LlmUnavailableException($"{Endpoint.Key} could not be reached.", inner: e);
        }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new LlmUnavailableException($"{Endpoint.Key} did not answer in time.", inner: e);
        }
        using (response)
        {
            var body = await ReadCappedAsync(response, ct);
            ThrowForStatus(response, body);
            string? text, model;
            int inTokens, outTokens;
            try
            {
                (text, model, inTokens, outTokens) = ParseResponse(body);
            }
            catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
            {
                throw new LlmInvalidOutputException("The provider's response could not be read.", null); // body never surfaced
            }
            reservation.Settle(inTokens + outTokens);
            model ??= Endpoint.Model;
            if (string.IsNullOrWhiteSpace(text))
                throw new LlmInvalidOutputException("The provider returned no answer.", null, inTokens, outTokens, model);
            T value;
            try
            {
                value = JsonSerializer.Deserialize<T>(text, Web)!;
            }
            catch (JsonException)
            {
                throw new LlmInvalidOutputException("The answer was not valid JSON.", text, inTokens, outTokens, model);
            }
            var cost = Domain.Ai.LlmUsage.Cost(inTokens, outTokens, Endpoint.CostInPer1M, Endpoint.CostOutPer1M);
            return new LlmResult<T>(value, model, inTokens, outTokens, Endpoint.Key, Endpoint.Id, cost, schema.Hash);
        }
    }

    protected abstract HttpRequestMessage BuildRequest(LlmJsonRequest request, JsonObject schema);

    /// <summary>A buffered body with Content-Length: some OpenAI-compatible servers and proxies refuse chunked uploads.</summary>
    protected static StringContent Json(JsonObject body) => new(body.ToJsonString(), System.Text.Encoding.UTF8, "application/json");

    /// <returns>The answer text, the model that produced it, and token counts.</returns>
    protected abstract (string? Text, string? Model, int InputTokens, int OutputTokens) ParseResponse(string body);

    protected static async Task<string> ReadCappedAsync(HttpResponseMessage response, CancellationToken ct, int max = MaxResponseChars)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        var buffer = new char[Math.Min(max, 1 << 20) + 1];
        var sb = new System.Text.StringBuilder();
        int n;
        while ((n = await reader.ReadAsync(buffer, ct)) > 0)
        {
            sb.Append(buffer, 0, n);
            if (sb.Length > max) throw new LlmInvalidOutputException("The answer was too long.", null);
        }
        return sb.ToString();
    }

    /// <summary>The endpoint guard's refusal, however deep the handler wrapped it.</summary>
    private static LlmEndpointRefusedException? Refused(Exception? e)
    {
        for (; e is not null; e = e.InnerException)
            if (e is LlmEndpointRefusedException r) return r;
        return null;
    }

    /// <summary>Sends a request that is not a completion (batch submit and poll), with the same error mapping.</summary>
    protected async Task<string> SendAsync(HttpRequestMessage message, int maxChars, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException e) when (Refused(e) is { } refused)
        {
            throw new LlmProviderConfigException($"{Endpoint.Key}: {refused.Message}", refused); // a setting to fix, not an outage
        }
        catch (HttpRequestException e)
        {
            throw new LlmUnavailableException($"{Endpoint.Key} could not be reached.", inner: e);
        }
        catch (TaskCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new LlmUnavailableException($"{Endpoint.Key} did not answer in time.", inner: e);
        }
        using (response)
        {
            var body = await ReadCappedAsync(response, ct, maxChars);
            ThrowForStatus(response, body);
            return body;
        }
    }

    /// <summary>One completion response read like a live answer; batch answers cost <paramref name="costFactor"/> of the list price.</summary>
    protected LlmResult<JsonElement> ReadCompletion(string body, decimal costFactor)
    {
        string? text, model;
        int inTokens, outTokens;
        try
        {
            (text, model, inTokens, outTokens) = ParseResponse(body);
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new LlmInvalidOutputException("The provider's response could not be read.", null);
        }
        model ??= Endpoint.Model;
        if (string.IsNullOrWhiteSpace(text)) throw new LlmInvalidOutputException("The provider returned no answer.", null, inTokens, outTokens, model);
        JsonElement value;
        try
        {
            using var doc = JsonDocument.Parse(text);
            value = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new LlmInvalidOutputException("The answer was not valid JSON.", text, inTokens, outTokens, model);
        }
        var cost = Domain.Ai.LlmUsage.Cost(inTokens, outTokens, Endpoint.CostInPer1M, Endpoint.CostOutPer1M) * costFactor;
        return new LlmResult<JsonElement>(value, model, inTokens, outTokens, Endpoint.Key, Endpoint.Id, cost, null);
    }

    private void ThrowForStatus(HttpResponseMessage response, string body)
    {
        var status = (int)response.StatusCode;
        if (response.IsSuccessStatusCode) return;
        // Provider error bodies may echo the request: never logged or stored; only QuotaHint's checked identifiers are used.
        if (status is >= 300 and < 400)
            throw new LlmProviderConfigException($"{Endpoint.Key}: the URL redirects (HTTP {status.ToString(CultureInfo.InvariantCulture)}). Enter the final URL.");
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            var (hint, delay) = QuotaHint(body);
            throw new LlmUnavailableException($"{Endpoint.Key} is rate limiting requests{hint}.", RetryAfter(response) ?? delay ?? TimeSpan.FromMinutes(1));
        }
        if (status >= 500 || response.StatusCode == HttpStatusCode.RequestTimeout)
        {
            // These are the provider's side, not ours: say so plainly (HTTP 503 is "overloaded", not an error in this app).
            var why = status switch
            {
                503 => "is overloaded or down for the moment",
                502 or 504 => "had a gateway problem",
                408 => "timed out",
                _ => "had an internal error",
            };
            throw new LlmUnavailableException($"{Endpoint.Key} {why} (HTTP {status.ToString(CultureInfo.InvariantCulture)}). This is on the provider's side; try again later.",
                RetryAfter(response));
        }
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new LlmProviderConfigException($"{Endpoint.Key} refused the API key (HTTP {status.ToString(CultureInfo.InvariantCulture)}).");
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new LlmProviderConfigException($"{Endpoint.Key}: the model or URL was not found (HTTP 404).");
        throw new LlmProviderException($"{Endpoint.Key} rejected the request (HTTP {status.ToString(CultureInfo.InvariantCulture)}). Check the model and schema support settings.");
    }

    private static readonly System.Text.RegularExpressions.Regex SafeToken = new(@"^[A-Za-z0-9_.:/-]{1,120}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Why a 429 happened, from the structured fields only (Google: QuotaFailure quota id and limit, RetryInfo;
    /// OpenAI-style: error code). Free text in the body is never used: it may echo the request. Every value must be a
    /// plain identifier or number, or it is left out.
    /// </summary>
    internal static (string Hint, TimeSpan? Delay) QuotaHint(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("error", out var error) || error.ValueKind != JsonValueKind.Object) return ("", null);
            string? Safe(JsonElement e, string name) =>
                e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.String or JsonValueKind.Number
                && SafeToken.IsMatch(v.ToString()) ? v.ToString() : null;
            TimeSpan? delay = null;
            var quotas = new List<(string Id, string? Limit, string? Model)>();
            if (error.TryGetProperty("details", out var details) && details.ValueKind == JsonValueKind.Array)
                foreach (var d in details.EnumerateArray())
                {
                    var type = Safe(d, "@type") ?? "";
                    if (type.EndsWith("RetryInfo", StringComparison.Ordinal) && Safe(d, "retryDelay") is { } rd
                        && double.TryParse(rd.TrimEnd('s'), NumberStyles.Float, CultureInfo.InvariantCulture, out var secs))
                        delay = TimeSpan.FromSeconds(Math.Clamp(secs, 1, 3600));
                    if (type.EndsWith("QuotaFailure", StringComparison.Ordinal) && d.TryGetProperty("violations", out var vs) && vs.ValueKind == JsonValueKind.Array)
                        foreach (var v in vs.EnumerateArray().Take(3))
                            if (Safe(v, "quotaId") is { } id)
                            {
                                string? model = null;
                                if (v.TryGetProperty("quotaDimensions", out var dims)) model = Safe(dims, "model");
                                quotas.Add((id, Safe(v, "quotaValue"), model));
                            }
                }
            if (quotas.Count > 0)
            {
                var q = quotas[0];
                var what = q.Limit == "0" ? $": this model has no quota on this key (limit 0{(q.Model is null ? "" : ", model " + q.Model)}). Choose another model, or enable billing for the key's project"
                    : q.Id.Contains("PerDay", StringComparison.Ordinal) ? $": the daily quota is used up ({q.Id}{(q.Limit is null ? "" : ", limit " + q.Limit)}). It resets at midnight Pacific time"
                    : $" ({q.Id}{(q.Limit is null ? "" : ", limit " + q.Limit)})";
                return (what, delay);
            }
            var code = Safe(error, "code") is { } c && !int.TryParse(c, out _) ? c : Safe(error, "type");
            return (code is null ? "" : $" ({code})", delay);
        }
        catch (JsonException)
        {
            return ("", null);
        }
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        var wait = header?.Delta ?? (header?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
        return wait is { } w ? TimeSpan.FromSeconds(Math.Clamp(w.TotalSeconds, 1, 3600)) : null;
    }

    public virtual Task<BatchHandle> SubmitBatchAsync(IReadOnlyList<BatchRequest> requests, CancellationToken ct) =>
        throw new NotSupportedException($"{Endpoint.Key} has no batch mode.");

    public virtual Task<BatchStatus> PollBatchAsync(BatchHandle handle, CancellationToken ct) =>
        throw new NotSupportedException($"{Endpoint.Key} has no batch mode.");

    protected static int Tokens(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? Math.Max(0, i) : 0;
}

/// <summary>Native Gemini API with structured output: <c>responseMimeType</c> + <c>responseSchema</c> (doc 04 §1).</summary>
public sealed partial class GeminiProvider(HttpClient http, LlmEndpoint endpoint, LlmRateLimiter limiter) : HttpLlmProvider(http, endpoint, limiter)
{
    protected override SchemaDialect Dialect => SchemaDialect.Gemini;

    /// <summary>Batch answers cost half the list price (ADR 0015).</summary>
    public const decimal BatchCostFactor = 0.5m;

    /// <summary>Inline batch requests are limited to 20 MB by the API; we stay well under.</summary>
    public const int MaxBatchRequestChars = 15_000_000;

    public const int MaxBatchResponseChars = 64_000_000;

    protected override HttpRequestMessage BuildRequest(LlmJsonRequest request, JsonObject schema)
    {
        var url = new Uri(Endpoint.BaseUrl, $"v1beta/models/{Uri.EscapeDataString(Endpoint.Model)}:generateContent");
        var body = Body(request, schema);
        Domain.Ai.ExtraRequestSettings.MergeInto(body["generationConfig"]!.AsObject(), Endpoint.Extras); // e.g. thinkingConfig, maxOutputTokens
        var message = new HttpRequestMessage(HttpMethod.Post, url) { Content = Json(body) };
        message.Headers.Add("x-goog-api-key", Endpoint.ApiKey);
        return message;
    }

    private static JsonObject Body(LlmJsonRequest request, JsonObject schema) => new()
        {
            ["systemInstruction"] = new JsonObject { ["parts"] = new JsonArray(new JsonObject { ["text"] = request.SystemPrompt }) },
            ["contents"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["parts"] = new JsonArray(new JsonObject { ["text"] = request.Input }),
            }),
            ["generationConfig"] = new JsonObject
            {
                ["responseMimeType"] = "application/json",
                ["responseSchema"] = schema.DeepClone(),
                ["temperature"] = 0,
            },
        };

    /// <summary>
    /// Gemini Batch API, inline requests: <c>POST models/{model}:batchGenerateContent</c>; each request carries our key
    /// in its metadata. The returned operation name ("batches/…") is the handle.
    /// </summary>
    public override async Task<BatchHandle> SubmitBatchAsync(IReadOnlyList<BatchRequest> requests, CancellationToken ct)
    {
        var items = new JsonArray();
        foreach (var r in requests)
        {
            var schema = SchemaLibrary.For(r.Request.SchemaName, Dialect, Endpoint.Support);
            items.Add(new JsonObject { ["request"] = Body(r.Request, schema.Schema), ["metadata"] = new JsonObject { ["key"] = r.Key } });
        }
        var body = new JsonObject
        {
            ["batch"] = new JsonObject
            {
                ["display_name"] = "talent-reservoir-" + DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture),
                ["input_config"] = new JsonObject { ["requests"] = new JsonObject { ["requests"] = items } },
            },
        };
        var json = body.ToJsonString();
        if (json.Length > MaxBatchRequestChars) throw new ArgumentException("The batch is too large to send inline.", nameof(requests));
        var url = new Uri(Endpoint.BaseUrl, $"v1beta/models/{Uri.EscapeDataString(Endpoint.Model)}:batchGenerateContent");
        using var message = new HttpRequestMessage(HttpMethod.Post, url) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
        message.Headers.Add("x-goog-api-key", Endpoint.ApiKey);
        var answer = await SendAsync(message, MaxResponseChars, ct);
        string? name;
        try
        {
            using var doc = JsonDocument.Parse(answer);
            name = doc.RootElement.TryGetProperty("name", out var n) ? n.GetString() : null;
        }
        catch (JsonException)
        {
            name = null;
        }
        if (name is null || !BatchName().IsMatch(name)) throw new LlmProviderException($"{Endpoint.Key} accepted the batch but returned no usable batch name.");
        return new BatchHandle(Endpoint.Key, name);
    }

    /// <summary>
    /// <c>GET batches/{id}</c>. Read leniently: the state may sit in <c>metadata.state</c> or <c>state</c>, with a
    /// <c>BATCH_STATE_</c> or <c>JOB_STATE_</c> prefix, and inline answers under <c>response</c>, <c>dest</c> or
    /// <c>metadata.output</c> as <c>inlinedResponses</c> (possibly nested once).
    /// </summary>
    public override async Task<BatchStatus> PollBatchAsync(BatchHandle handle, CancellationToken ct)
    {
        if (!BatchName().IsMatch(handle.Id)) throw new ArgumentException("Not a batch name.", nameof(handle));
        using var message = new HttpRequestMessage(HttpMethod.Get, new Uri(Endpoint.BaseUrl, "v1beta/" + handle.Id));
        message.Headers.Add("x-goog-api-key", Endpoint.ApiKey);
        var body = await SendAsync(message, MaxBatchResponseChars, ct);
        return ReadBatch(body);
    }

    internal BatchStatus ReadBatch(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var state = new[] { Prop(Prop(root, "metadata"), "state"), Prop(root, "state"), Prop(Prop(root, "batch"), "state") }
            .Select(e => e.ValueKind == JsonValueKind.String ? e.GetString() : null).FirstOrDefault(v => v is not null) ?? "";
        var done = Prop(root, "done").ValueKind == JsonValueKind.True;
        if (state.EndsWith("FAILED", StringComparison.Ordinal) || state.EndsWith("CANCELLED", StringComparison.Ordinal) || state.EndsWith("EXPIRED", StringComparison.Ordinal))
            return new BatchStatus(BatchState.Failed, [], $"The batch ended as {Safe(state)}.");
        if (Prop(root, "error").ValueKind == JsonValueKind.Object)
            return new BatchStatus(BatchState.Failed, [], "The provider reported an error for the batch.");
        if (!state.EndsWith("SUCCEEDED", StringComparison.Ordinal) && !done) return new BatchStatus(BatchState.Running, []);

        var inlined = Inlined(root);
        if (inlined.ValueKind != JsonValueKind.Array)
            return new BatchStatus(BatchState.Failed, [], "The batch finished without inline answers.");
        var results = new List<BatchItemResult>();
        var index = 0;
        foreach (var item in inlined.EnumerateArray())
        {
            var key = Prop(Prop(item, "metadata"), "key") is { ValueKind: JsonValueKind.String } k ? k.GetString()! : index.ToString(CultureInfo.InvariantCulture);
            index++;
            if (Prop(item, "response") is not { ValueKind: JsonValueKind.Object } response)
            {
                results.Add(new BatchItemResult(key, null, "The provider returned an error for this request."));
                continue;
            }
            try
            {
                results.Add(new BatchItemResult(key, ReadCompletion(response.GetRawText(), BatchCostFactor), null));
            }
            catch (LlmInvalidOutputException e)
            {
                results.Add(new BatchItemResult(key, null, e.Message, e.InputTokens, e.OutputTokens, e.Model));
            }
        }
        return new BatchStatus(BatchState.Succeeded, results);
    }

    private static JsonElement Inlined(JsonElement root)
    {
        foreach (var holder in new[] { Prop(root, "response"), Prop(root, "dest"), Prop(Prop(root, "metadata"), "output"), Prop(root, "output"), Prop(Prop(root, "batch"), "output") })
        {
            var e = Prop(holder, "inlinedResponses");
            if (e.ValueKind == JsonValueKind.Object) e = Prop(e, "inlinedResponses");
            if (e.ValueKind == JsonValueKind.Array) return e;
        }
        return default;
    }

    private static JsonElement Prop(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) ? v : default;

    private static string Safe(string state) => state.Length <= 40 && state.All(c => char.IsAsciiLetterUpper(c) || c == '_') ? state : "an unknown state";

    [System.Text.RegularExpressions.GeneratedRegex("^batches/[A-Za-z0-9_-]{1,128}$")]
    private static partial System.Text.RegularExpressions.Regex BatchName();

    protected override (string?, string?, int, int) ParseResponse(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var usage = root.TryGetProperty("usageMetadata", out var u) ? u : default;
        // Thinking tokens are billed as output (at the output price) but are not in candidatesTokenCount: add them, so
        // Admin -> AI shows what Google charges.
        var (inTokens, outTokens) = (Tokens(usage, "promptTokenCount"), Tokens(usage, "candidatesTokenCount") + Tokens(usage, "thoughtsTokenCount"));
        var model = root.TryGetProperty("modelVersion", out var mv) ? mv.GetString() : null;
        if (!root.TryGetProperty("candidates", out var candidates) || candidates.GetArrayLength() == 0)
            throw new LlmInvalidOutputException("The provider blocked or did not return an answer.", null, inTokens, outTokens, model);
        var first = candidates[0];
        if (first.TryGetProperty("finishReason", out var reason) && reason.GetString() is { } r && r is not ("STOP" or "MAX_TOKENS"))
            throw new LlmInvalidOutputException($"The provider stopped the answer ({r}).", null, inTokens, outTokens, model);
        var text = first.TryGetProperty("content", out var content) && content.TryGetProperty("parts", out var parts)
            ? string.Concat(parts.EnumerateArray().Select(p => p.TryGetProperty("text", out var t) ? t.GetString() : null))
            : null;
        return (text, model, inTokens, outTokens);
    }
}

/// <summary>Any <c>/chat/completions</c> endpoint with strict <c>json_schema</c> output (OpenAI, OpenRouter, Groq, ...).</summary>
public sealed class OpenAiCompatibleProvider(HttpClient http, LlmEndpoint endpoint, LlmRateLimiter limiter) : HttpLlmProvider(http, endpoint, limiter)
{
    protected override SchemaDialect Dialect => SchemaDialect.OpenAiStrict;

    protected override HttpRequestMessage BuildRequest(LlmJsonRequest request, JsonObject schema)
    {
        var url = new Uri(Endpoint.BaseUrl.ToString().TrimEnd('/') + "/chat/completions");
        var body = new JsonObject
        {
            ["model"] = Endpoint.Model,
            ["temperature"] = 0,
            ["messages"] = new JsonArray(
                new JsonObject { ["role"] = "system", ["content"] = request.SystemPrompt },
                new JsonObject { ["role"] = "user", ["content"] = request.Input }),
            ["response_format"] = new JsonObject
            {
                ["type"] = "json_schema",
                ["json_schema"] = new JsonObject { ["name"] = request.SchemaName.Replace('.', '_'), ["strict"] = true, ["schema"] = schema.DeepClone() },
            },
        };
        Domain.Ai.ExtraRequestSettings.MergeInto(body, Endpoint.Extras); // e.g. max_tokens, reasoning switches
        var message = new HttpRequestMessage(HttpMethod.Post, url) { Content = Json(body) };
        message.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", Endpoint.ApiKey);
        return message;
    }

    protected override (string?, string?, int, int) ParseResponse(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var usage = root.TryGetProperty("usage", out var u) ? u : default;
        var (inTokens, outTokens) = (Tokens(usage, "prompt_tokens"), Tokens(usage, "completion_tokens"));
        var model = root.TryGetProperty("model", out var m) ? m.GetString() : null;
        if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
            throw new LlmInvalidOutputException("The provider did not return an answer.", null, inTokens, outTokens, model);
        var message = choices[0].GetProperty("message");
        if (message.TryGetProperty("refusal", out var refusal) && refusal.ValueKind == JsonValueKind.String)
            throw new LlmInvalidOutputException("The provider refused to answer.", null, inTokens, outTokens, model);
        return (message.TryGetProperty("content", out var c) ? c.GetString() : null, model, inTokens, outTokens);
    }
}

/// <summary>
/// Per-provider request and token budget per minute (doc 04 §1), in the Worker process. Waits briefly when a limit is
/// reached; a longer wait becomes <see cref="LlmUnavailableException"/> so the queue holds the work instead.
/// </summary>
public sealed class LlmRateLimiter
{
    public static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private readonly Dictionary<Guid, List<Entry>> _calls = [];
    private readonly TimeProvider _time;

    public LlmRateLimiter(TimeProvider? time = null) => _time = time ?? TimeProvider.System;

    internal sealed class Entry(DateTimeOffset at, int tokens)
    {
        public DateTimeOffset At { get; } = at;
        public int Tokens { get; set; } = tokens;
    }

    /// <summary>One reserved call; <see cref="Settle"/> replaces the estimate with the real token count.</summary>
    public sealed class Reservation
    {
        private readonly LlmRateLimiter _owner;
        private readonly Entry _entry;

        internal Reservation(LlmRateLimiter owner, Entry entry) => (_owner, _entry) = (owner, entry);

        public void Settle(int actualTokens)
        {
            lock (_owner._calls) _entry.Tokens = Math.Max(0, actualTokens);
        }
    }

    public async Task<Reservation> AcquireAsync(Guid provider, string key, int rpm, int tpm, int tokens, CancellationToken ct)
    {
        var waited = TimeSpan.Zero;
        while (true)
        {
            TimeSpan wait;
            lock (_calls)
            {
                var now = _time.GetUtcNow();
                if (!_calls.TryGetValue(provider, out var list)) _calls[provider] = list = [];
                list.RemoveAll(c => now - c.At >= Window);
                var used = list.Sum(c => c.Tokens);
                var fits = (rpm <= 0 || list.Count < rpm) && (tpm <= 0 || used + tokens <= tpm || list.Count == 0);
                if (fits)
                {
                    var entry = new Entry(now, tokens);
                    list.Add(entry);
                    return new Reservation(this, entry);
                }
                wait = list.Count > 0 ? Window - (now - list[0].At) + TimeSpan.FromMilliseconds(50) : TimeSpan.FromSeconds(1);
            }
            if (waited + wait > MaxWait) throw new LlmUnavailableException($"{key} is at its configured rate limit.", wait);
            await Task.Delay(wait, _time, ct);
            waited += wait;
        }
    }
}
