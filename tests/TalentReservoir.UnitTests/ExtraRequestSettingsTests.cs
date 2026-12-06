using TalentReservoir.Domain.Ai;
using Xunit;

namespace TalentReservoir.UnitTests;

public sealed class ExtraRequestSettingsTests
{
    [Theory]
    [InlineData(null, LlmProviderKind.OpenAiCompatible, true)]
    [InlineData("  ", LlmProviderKind.OpenAiCompatible, true)]
    [InlineData("""{"max_tokens":8192,"reasoning_budget":4096}""", LlmProviderKind.OpenAiCompatible, true)]
    [InlineData("""{"thinkingConfig":{"thinkingBudget":0}}""", LlmProviderKind.Gemini, true)]
    [InlineData("""{"Model":"other"}""", LlmProviderKind.OpenAiCompatible, false)]
    [InlineData("""{"store":true}""", LlmProviderKind.OpenAiCompatible, false)]
    [InlineData("""{"responseSchema":{}}""", LlmProviderKind.Gemini, false)]
    [InlineData("""{"max_tokens":""", LlmProviderKind.OpenAiCompatible, false)]
    [InlineData("42", LlmProviderKind.OpenAiCompatible, false)]
    [InlineData("""{"provider":{"data_collection":"allow"}}""", LlmProviderKind.OpenAiCompatible, false)]
    [InlineData("""{"models":["a/b"],"route":"fallback"}""", LlmProviderKind.OpenAiCompatible, false)]
    [InlineData("""{"extra_body":{"model":"x"}}""", LlmProviderKind.OpenAiCompatible, false)]
    [InlineData("""{"reasoning":{"effort":"low","exclude":true}}""", LlmProviderKind.OpenAiCompatible, false)]
    [InlineData("""{"chat_template_kwargs":{"enable_thinking":false}}""", LlmProviderKind.OpenAiCompatible, true)]
    [InlineData("""{"response_json_schema":{}}""", LlmProviderKind.Gemini, false)]
    [InlineData("""{"thinkingConfig":{"includeThoughts":true}}""", LlmProviderKind.Gemini, false)]
    [InlineData("""{"max_tokens":1,"max_tokens":2}""", LlmProviderKind.OpenAiCompatible, false)]
    public void Only_one_object_without_our_own_settings_is_accepted(string? json, LlmProviderKind kind, bool valid) =>
        Assert.Equal(valid, ExtraRequestSettings.Validate(json, kind) is null);

    [Fact]
    public void Deep_or_long_values_are_refused()
    {
        Assert.NotNull(ExtraRequestSettings.Validate("{\"a\":\"" + new string('x', ExtraRequestSettings.MaxLength) + "\"}", LlmProviderKind.OpenAiCompatible));
        Assert.NotNull(ExtraRequestSettings.Validate(string.Concat(Enumerable.Repeat("{\"a\":", 12)) + "1" + new string('}', 12), LlmProviderKind.OpenAiCompatible));
    }
}
