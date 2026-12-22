using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Llm;
using TalentReservoir.Domain.Ai;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Llm;

/// <summary>Provider API keys, encrypted at rest with Data Protection, bound to org and provider (rule 7).</summary>
public sealed class LlmSecrets(IDataProtectionProvider provider)
{
    private const string Purpose = "TalentReservoir.LlmProvider.ApiKey.v1";

    private IDataProtector For(Guid orgId, Guid providerId) => provider.CreateProtector(Purpose, orgId.ToString(), providerId.ToString());

    public byte[] Protect(Guid orgId, Guid providerId, string apiKey) => For(orgId, providerId).Protect(Encoding.UTF8.GetBytes(apiKey));

    public string Unprotect(Guid orgId, Guid providerId, byte[] cipher)
    {
        try
        {
            return Encoding.UTF8.GetString(For(orgId, providerId).Unprotect(cipher));
        }
        catch (CryptographicException e)
        {
            throw new LlmProviderConfigException("The stored API key could not be decrypted. Enter it again.", e);
        }
    }
}

/// <summary>
/// The provider for a purpose from Admin → AI routing (doc 04 §1), with its fallback. Worker only: it decrypts keys.
/// Before Phase 6 an org has no routes, and the work waits.
/// </summary>
public sealed class LlmProviderRouter(AppDbContext db, LlmSecrets secrets, IHttpClientFactory http, LlmRateLimiter limiter,
    Configuration.TalentReservoirSettings settings) : ILlmProviderRouter, ILlmProviderFactory
{
    public const string HttpClientName = "llm";

    public async Task<ILlmProvider?> ProviderForAsync(string purpose, CancellationToken ct)
    {
        var route = await db.LlmRoutes.AsNoTracking().SingleOrDefaultAsync(r => r.Purpose == purpose, ct);
        if (route is null) return null;
        var ids = new[] { route.ProviderId, route.FallbackProviderId ?? Guid.Empty };
        var configs = await db.LlmProviders.AsNoTracking().Where(p => ids.Contains(p.Id) && p.Enabled).ToListAsync(ct);
        var primary = configs.FirstOrDefault(p => p.Id == route.ProviderId);
        var fallback = configs.FirstOrDefault(p => p.Id == route.FallbackProviderId);
        // A provider that cannot even be built (no key, key ring lost) is skipped, so the fallback still serves.
        var chain = new List<ILlmProvider>();
        LlmProviderException? broken = null;
        foreach (var config in new[] { primary, fallback }.OfType<LlmProviderConfig>())
        {
            try
            {
                chain.Add(Create(config));
            }
            catch (LlmProviderException e)
            {
                broken ??= e;
            }
        }
        if (chain.Count == 0 && broken is not null) throw new LlmProviderConfigException(broken.Message, broken);
        return chain.Count switch
        {
            0 => null,
            1 => chain[0],
            _ => new FallbackLlmProvider(chain[0], chain[1]),
        };
    }

    public ILlmProvider Create(LlmProviderConfig config)
    {
        if (config.ApiKeyEncrypted is null) throw new LlmProviderConfigException($"{config.Key} has no API key.");
        // Checked again here: the list may have changed since the admin saved the URL (ADR 0030).
        if (LlmEndpointGuard.Problem(settings.LlmPrivateHosts, config.BaseUrl) is { } problem)
            throw new LlmProviderConfigException($"{config.Key}: {problem}");
        var endpoint = new LlmEndpoint(config.Id, config.Key, new Uri(config.BaseUrl.TrimEnd('/') + "/"), config.Model,
            secrets.Unprotect(config.OrgId, config.Id, config.ApiKeyEncrypted),
            config.DataPolicy == LlmProviderDataPolicy.NoTraining ? LlmDataPolicy.NoTraining : LlmDataPolicy.TrainingAllowed,
            config.Rpm, config.Tpm, config.CostInPer1M, config.CostOutPer1M, new SchemaSupport(config.SupportsPattern, config.SupportsLengthLimits),
            config.ExtraRequestJson);
        var client = http.CreateClient(HttpClientName);
        return config.Kind == LlmProviderKind.Gemini
            ? new GeminiProvider(client, endpoint, limiter)
            : new OpenAiCompatibleProvider(client, endpoint, limiter);
    }
}

/// <summary>A client for one configured provider, without routing or fallback (batch mode talks to the provider that took the batch).</summary>
public interface ILlmProviderFactory
{
    ILlmProvider Create(LlmProviderConfig config);
}

/// <summary>
/// Primary, then fallback when the primary is unavailable or refuses (doc 04 §1). Reports the stricter data policy, so
/// the input is redacted for whichever of the two may train on it.
/// </summary>
public sealed class FallbackLlmProvider(ILlmProvider primary, ILlmProvider fallback) : ILlmProvider
{
    public string Id => primary.Id;

    public LlmDataPolicy DataPolicy =>
        primary.DataPolicy == LlmDataPolicy.TrainingAllowed || fallback.DataPolicy == LlmDataPolicy.TrainingAllowed
            ? LlmDataPolicy.TrainingAllowed : LlmDataPolicy.NoTraining;

    public async Task<LlmResult<T>> CompleteJsonAsync<T>(LlmJsonRequest request, CancellationToken ct)
    {
        try
        {
            return await primary.CompleteJsonAsync<T>(request, ct);
        }
        catch (Exception e) when (e is LlmUnavailableException or LlmProviderException)
        {
            return await fallback.CompleteJsonAsync<T>(request, ct);
        }
    }

    public Task<BatchHandle> SubmitBatchAsync(IReadOnlyList<BatchRequest> requests, CancellationToken ct) => primary.SubmitBatchAsync(requests, ct);
    public Task<BatchStatus> PollBatchAsync(BatchHandle handle, CancellationToken ct) => primary.PollBatchAsync(handle, ct);
}
