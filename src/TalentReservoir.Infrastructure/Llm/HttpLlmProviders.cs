using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using TalentReservoir.Application.Llm;

namespace TalentReservoir.Infrastructure.Llm;

/// <summary>Everything a provider client needs, the API key decrypted (Worker only, never logged).</summary>
public sealed record LlmEndpoint(
    Guid? Id, string Key, Uri BaseUrl, string Model, string ApiKey, LlmDataPolicy DataPolicy, int Rpm, int Tpm,
    decimal CostInPer1M, decimal CostOutPer1M, SchemaSupport Support)
{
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

    private static async Task<string> ReadCappedAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);
        var buffer = new char[MaxResponseChars + 1];
        var read = 0;
        int n;
        while (read < buffer.Length && (n = await reader.ReadAsync(buffer.AsMemory(read), ct)) > 0) read += n;
        if (read > MaxResponseChars) throw new LlmInvalidOutputException("The answer was too long.", null);
        return new string(buffer, 0, read);
    }

    private void ThrowForStatus(HttpResponseMessage response, string body)
    {
        var status = (int)response.StatusCode;
        if (response.IsSuccessStatusCode) return;
        _ = body; // provider error bodies may echo the request: never logged or stored
        if (status is >= 300 and < 400)
            throw new LlmProviderConfigException($"{Endpoint.Key}: the URL redirects (HTTP {status.ToString(CultureInfo.InvariantCulture)}). Enter the final URL.");
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new LlmUnavailableException($"{Endpoint.Key} is rate limiting requests.", RetryAfter(response) ?? TimeSpan.FromMinutes(1));
        if (status >= 500 || response.StatusCode == HttpStatusCode.RequestTimeout)
            throw new LlmUnavailableException($"{Endpoint.Key} answered HTTP {status.ToString(CultureInfo.InvariantCulture)}.", RetryAfter(response));
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new LlmProviderConfigException($"{Endpoint.Key} refused the API key (HTTP {status.ToString(CultureInfo.InvariantCulture)}).");
        if (response.StatusCode == HttpStatusCode.NotFound)
            throw new LlmProviderConfigException($"{Endpoint.Key}: the model or URL was not found (HTTP 404).");
        throw new LlmProviderException($"{Endpoint.Key} rejected the request (HTTP {status.ToString(CultureInfo.InvariantCulture)}). Check the model and schema support settings.");
    }

    private static TimeSpan? RetryAfter(HttpResponseMessage response)
    {
        var header = response.Headers.RetryAfter;
        var wait = header?.Delta ?? (header?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
        return wait is { } w ? TimeSpan.FromSeconds(Math.Clamp(w.TotalSeconds, 1, 3600)) : null;
    }

    public Task<BatchHandle> SubmitBatchAsync(IEnumerable<LlmJsonRequest> requests, CancellationToken ct) =>
        throw new NotSupportedException("Batch mode comes with the backlog import (Phase 9).");

    public Task<BatchStatus> PollBatchAsync(BatchHandle handle, CancellationToken ct) =>
        throw new NotSupportedException("Batch mode comes with the backlog import (Phase 9).");

    protected static int Tokens(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.TryGetInt32(out var i) ? Math.Max(0, i) : 0;
}

/// <summary>Native Gemini API with structured output: <c>responseMimeType</c> + <c>responseSchema</c> (doc 04 §1).</summary>
public sealed class GeminiProvider(HttpClient http, LlmEndpoint endpoint, LlmRateLimiter limiter) : HttpLlmProvider(http, endpoint, limiter)
{
    protected override SchemaDialect Dialect => SchemaDialect.Gemini;

    protected override HttpRequestMessage BuildRequest(LlmJsonRequest request, JsonObject schema)
    {
        var url = new Uri(Endpoint.BaseUrl, $"v1beta/models/{Uri.EscapeDataString(Endpoint.Model)}:generateContent");
        var body = new JsonObject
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
        var message = new HttpRequestMessage(HttpMethod.Post, url) { Content = Json(body) };
        message.Headers.Add("x-goog-api-key", Endpoint.ApiKey);
        return message;
    }

    protected override (string?, string?, int, int) ParseResponse(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        var usage = root.TryGetProperty("usageMetadata", out var u) ? u : default;
        var (inTokens, outTokens) = (Tokens(usage, "promptTokenCount"), Tokens(usage, "candidatesTokenCount"));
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
