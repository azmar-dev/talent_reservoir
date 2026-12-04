using System.Collections.Concurrent;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NJsonSchema;

namespace TalentReservoir.Infrastructure.Llm;

/// <summary>Which JSON Schema keywords an endpoint accepts (ADR 0001).</summary>
public enum SchemaDialect { Gemini, OpenAiStrict }

public sealed record SchemaSupport(bool Pattern, bool LengthLimits);

/// <summary>A translated schema and the hash recorded with each call (ADR 0001 §6).</summary>
public sealed record TranslatedSchema(JsonObject Schema, string Hash);

/// <summary>
/// The canonical schemas from /schemas (embedded): the only contract answers are validated against (ADR 0001), plus
/// the per-provider translations, cached.
/// </summary>
public static class SchemaLibrary
{
    private static readonly ConcurrentDictionary<string, string> Raw = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, JsonSchema> Validators = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<(string, SchemaDialect, SchemaSupport), TranslatedSchema> Translated = new();

    public static string Text(string name) => Raw.GetOrAdd(name, n =>
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"TalentReservoir.Infrastructure.Schemas.{n}.json")
                           ?? throw new InvalidOperationException($"Schema {n} is not embedded.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    });

    public static JsonObject Canonical(string name) => (JsonObject)JsonNode.Parse(Text(name))!;

    /// <summary>Validation errors against the canonical schema ("path: kind"); empty when valid.</summary>
    public static IReadOnlyList<string> Validate(string name, string json)
    {
        var schema = Validators.GetOrAdd(name, n => JsonSchema.FromJsonAsync(Text(n)).GetAwaiter().GetResult());
        return schema.Validate(json).Select(e => $"{e.Path}: {e.Kind}").Distinct().Take(30).ToList();
    }

    public static TranslatedSchema For(string name, SchemaDialect dialect, SchemaSupport support) =>
        Translated.GetOrAdd((name, dialect, support), key =>
        {
            var schema = SchemaTranslator.Translate(Canonical(key.Item1), key.Item2, key.Item3);
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(schema.ToJsonString())))[..12].ToLowerInvariant();
            return new TranslatedSchema(schema, hash);
        });
}

/// <summary>
/// Canonical (2020-12) → what a provider accepts (ADR 0001 §2). Gemini: type arrays become <c>nullable</c>; no
/// <c>additionalProperties</c>, <c>$schema</c> or <c>$id</c>. OpenAI strict: every property required, formerly optional
/// ones nullable, <c>additionalProperties: false</c> everywhere. Unsupported keywords are dropped for both.
/// </summary>
public static class SchemaTranslator
{
    private static readonly string[] LengthKeywords = ["maxLength", "minLength", "maxItems", "minItems"];

    public static JsonObject Translate(JsonObject canonical, SchemaDialect dialect, SchemaSupport support)
    {
        var copy = (JsonObject)canonical.DeepClone();
        copy.Remove("$schema");
        copy.Remove("$id");
        copy.Remove("title");
        Visit(copy, dialect, support);
        return copy;
    }

    private static void Visit(JsonObject node, SchemaDialect dialect, SchemaSupport support)
    {
        if (!support.Pattern) node.Remove("pattern");
        if (!support.LengthLimits) foreach (var k in LengthKeywords) node.Remove(k);
        if (dialect == SchemaDialect.Gemini) node.Remove("additionalProperties");

        if (node["type"] is JsonArray types)
        {
            var named = types.Select(t => t!.GetValue<string>()).ToList();
            var nullable = named.Remove("null");
            if (dialect == SchemaDialect.Gemini)
            {
                node["type"] = named.Single();
                if (nullable) node["nullable"] = true;
                if (node["enum"] is JsonArray e) node["enum"] = new JsonArray(e.Where(x => x is not null).Select(x => x!.DeepClone()).ToArray());
            }
        }

        if (node["properties"] is JsonObject props)
        {
            foreach (var (_, child) in props) if (child is JsonObject c) Visit(c, dialect, support);
            if (dialect == SchemaDialect.OpenAiStrict)
            {
                var required = (node["required"] as JsonArray)?.Select(x => x!.GetValue<string>()).ToHashSet(StringComparer.Ordinal) ?? [];
                foreach (var (name, child) in props)
                    if (!required.Contains(name) && child is JsonObject c) MakeNullable(c);
                node["required"] = new JsonArray(props.Select(p => (JsonNode)JsonValue.Create(p.Key)!).ToArray());
                node["additionalProperties"] = false;
            }
        }
        if (node["items"] is JsonObject items) Visit(items, dialect, support);
    }

    private static void MakeNullable(JsonObject node)
    {
        switch (node["type"])
        {
            case JsonValue v when v.GetValue<string>() != "null":
                node["type"] = new JsonArray(v.GetValue<string>(), "null");
                if (node["enum"] is JsonArray e && !e.Any(x => x is null)) e.Add(null);
                break;
            case JsonArray a when !a.Any(x => x!.GetValue<string>() == "null"):
                a.Add("null");
                break;
        }
    }

    /// <summary>
    /// "Required + nullable" back to "absent" (ADR 0001 §4): a null whose canonical property is optional and does not
    /// allow null is removed before validation.
    /// </summary>
    public static JsonNode? NormalizeNulls(JsonNode? value, JsonObject schema)
    {
        if (value is JsonObject obj && schema["properties"] is JsonObject props)
        {
            var required = (schema["required"] as JsonArray)?.Select(x => x!.GetValue<string>()).ToHashSet(StringComparer.Ordinal) ?? [];
            foreach (var name in obj.Select(p => p.Key).ToList())
            {
                if (props[name] is not JsonObject childSchema) continue;
                if (obj[name] is null && !required.Contains(name) && !AllowsNull(childSchema)) obj.Remove(name);
                else NormalizeNulls(obj[name], childSchema);
            }
        }
        else if (value is JsonArray arr && schema["items"] is JsonObject itemSchema)
        {
            foreach (var item in arr) NormalizeNulls(item, itemSchema);
        }
        return value;
    }

    private static bool AllowsNull(JsonObject schema) => schema["type"] switch
    {
        JsonArray a => a.Any(x => x!.GetValue<string>() == "null"),
        JsonValue v => v.GetValue<string>() == "null",
        _ => true,
    };
}

/// <summary>A prompt file split into rules (system) and tagged data (user), with untrusted values kept inside their tags.</summary>
public static class PromptTemplate
{
    /// <summary>Everything before the first line that opens a data tag is the system prompt.</summary>
    public static (string System, string User) Render(string template, IReadOnlyDictionary<string, string> values)
    {
        var lines = template.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var split = Array.FindIndex(lines, l => l.StartsWith('<') && !l.StartsWith("</", StringComparison.Ordinal));
        if (split < 0) split = lines.Length;
        var system = string.Join('\n', lines[..split]).Trim();
        var user = string.Join('\n', lines[split..]);
        foreach (var (key, value) in values) user = user.Replace("{{" + key + "}}", Contain(value), StringComparison.Ordinal);
        return (system, user.Trim());
    }

    /// <summary>Data cannot close its tag and pose as instructions: tag-like sequences are neutralised.</summary>
    public static string Contain(string value)
    {
        // Look-alikes first (full-width "＜/", zero-width and bidi controls between "<" and "/"), then the tag sequences.
        var normalized = value.Normalize(System.Text.NormalizationForm.FormKC);
        var sb = new System.Text.StringBuilder(normalized.Length);
        foreach (var c in normalized)
            if (c is not ('\u200B' or '\u200D' or '\u2060' or '\uFEFF') && !(c is >= '\u202A' and <= '\u202E') && !(c is >= '\u2066' and <= '\u2069'))
                sb.Append(c);
        // ZWNJ stays (Sorani and Persian spelling need it), but not between "<" and "/".
        return System.Text.RegularExpressions.Regex.Replace(sb.ToString(), "<[\\s\u200C]*/", "< /", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1))
            .Replace("{{", "{ {", StringComparison.Ordinal);
    }

    public static string Hash(string template) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(template)))[..12].ToLowerInvariant();

    public static string ToJson(object value) => JsonSerializer.Serialize(value, JsonOptions);

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
}
