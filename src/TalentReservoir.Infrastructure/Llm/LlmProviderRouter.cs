using TalentReservoir.Application.Llm;

namespace TalentReservoir.Infrastructure.Llm;

/// <summary>Until Phase 6 adds Admin → AI Providers, no provider is configured: LLM work waits in the queue.</summary>
public sealed class UnconfiguredLlmProviderRouter : ILlmProviderRouter
{
    public ILlmProvider? ProviderFor(string purpose) => null;
}
