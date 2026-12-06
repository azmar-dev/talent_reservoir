using System.Text.Json;
using System.Text.Json.Nodes;

namespace TalentReservoir.Domain.Ai;

/// <summary>
/// A provider's extra request settings: a JSON object an Admin adds to every live request, e.g. a token limit or a
/// reasoning switch (<c>{"max_tokens": 8192, "chat_template_kwargs": {"enable_thinking": false}}</c>). OpenAI-compatible:
/// merged into the request body; Gemini: merged into <c>generationConfig</c>. Keys that decide what is sent, how the
/// answer comes back, where the request is routed or whether the provider keeps the data are refused: only the
/// sampling, token-limit and reasoning settings listed here are accepted.
/// </summary>
public static class ExtraRequestSettings
{
    public const int MaxLength = 2000;

    // An allowlist, not a denylist: gateways accept routing and retention keys (OpenRouter "provider", "models",
    // "plugins"…) that would send CV text elsewhere or override the data policy (security review H1).
    // Value: null = any value; otherwise the sub-keys allowed in an object value.
    private static readonly Dictionary<string, HashSet<string>?> OpenAiAllowed = new(StringComparer.Ordinal)
    {
        ["max_tokens"] = null, ["max_completion_tokens"] = null, ["temperature"] = null, ["top_p"] = null, ["top_k"] = null,
        ["min_p"] = null, ["seed"] = null, ["stop"] = null, ["frequency_penalty"] = null, ["presence_penalty"] = null,
        ["repetition_penalty"] = null, ["reasoning_effort"] = null, ["reasoning_budget"] = null,
        ["reasoning"] = new(StringComparer.Ordinal) { "effort", "max_tokens", "enabled" },
        ["chat_template_kwargs"] = new(StringComparer.Ordinal) { "enable_thinking", "thinking", "reasoning_effort" },
    };

    private static readonly Dictionary<string, HashSet<string>?> GeminiAllowed = new(StringComparer.Ordinal)
    {
        ["maxOutputTokens"] = null, ["temperature"] = null, ["topP"] = null, ["topK"] = null, ["seed"] = null,
        ["stopSequences"] = null, ["presencePenalty"] = null, ["frequencyPenalty"] = null,
        ["thinkingConfig"] = new(StringComparer.Ordinal) { "thinkingBudget", "thinkingLevel" },
    };

    /// <summary>The settings an Admin may give for this kind of provider (shown in errors and help).</summary>
    public static IReadOnlyCollection<string> AllowedKeys(LlmProviderKind kind) =>
        (kind == LlmProviderKind.Gemini ? GeminiAllowed : OpenAiAllowed).Keys;

    /// <summary>Null when valid (an empty value is valid: no extras); otherwise the reason.</summary>
    public static string? Validate(string? json, LlmProviderKind kind)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        if (json.Length > MaxLength) return $"At most {MaxLength} characters.";
        List<KeyValuePair<string, JsonNode?>> props;
        try
        {
            if (JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = 8 }) is not JsonObject obj)
                return "Write one JSON object, like {\"max_tokens\": 8192}.";
            props = obj.ToList(); // duplicate names throw here, not in Parse
        }
        catch (JsonException)
        {
            return "Not valid JSON. Write one object, like {\"max_tokens\": 8192}.";
        }
        catch (ArgumentException)
        {
            return "A setting appears twice.";
        }
        var allowed = kind == LlmProviderKind.Gemini ? GeminiAllowed : OpenAiAllowed;
        var refused = new List<string>();
        foreach (var (key, value) in props)
        {
            if (!allowed.TryGetValue(key, out var sub)) refused.Add(key);
            else if (sub is not null)
            {
                if (value is not JsonObject inner) refused.Add(key);
                else refused.AddRange(inner.Select(p => p.Key).Where(k => !sub.Contains(k)).Select(k => $"{key}.{k}"));
            }
        }
        return refused.Count == 0 ? null
            : $"Not allowed here: {string.Join(", ", refused)}. Allowed: {string.Join(", ", allowed.Keys)}.";
    }

    /// <summary>The settings as an object to merge, or null for none. Call only with a value that passed <see cref="Validate"/>.</summary>
    public static JsonObject? Parse(string? json) => string.IsNullOrWhiteSpace(json) ? null : JsonNode.Parse(json) as JsonObject;

    /// <summary>Adds the settings to <paramref name="target"/>, replacing values of the same name.</summary>
    public static void MergeInto(JsonObject target, JsonObject? extras)
    {
        if (extras is null) return;
        foreach (var (key, value) in extras) target[key] = value?.DeepClone();
    }
}
