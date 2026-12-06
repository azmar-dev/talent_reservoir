using FluentValidation;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Api.Security;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Ai;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Candidates;
using TalentReservoir.Infrastructure.Llm;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Pipeline;
using TalentReservoir.Infrastructure.Security;
using static TalentReservoir.Api.Endpoints.EndpointHelpers;

namespace TalentReservoir.Api.Endpoints;

/// <summary>
/// Admin → AI (doc 04 §1–2, doc 08 /admin/ai): providers, routing per purpose, monthly budget, spend; and the skills
/// merge. API keys are encrypted here and never returned. The API never calls a provider (ADR 0003): "Test" queues a
/// job the Worker runs.
/// </summary>
public static class AiAdminEndpoints
{
    public const long MaxBodyBytes = 32 * 1024;

    public static IEndpointRouteBuilder MapAiAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin/ai").WithTags("AI").RequireAuthorization(Policies.Admin).WithMetadata(new BodySizeLimit(MaxBodyBytes));
        g.MapGet("/", OverviewAsync).Produces<AiOverview>().WithName("GetAiOverview");
        g.MapPost("/providers", CreateAsync).Validate<ProviderRequest>().Produces<ProviderView>(StatusCodes.Status201Created).WithName("CreateAiProvider");
        g.MapPut("/providers/{id:guid}", UpdateAsync).Validate<ProviderRequest>().Produces<ProviderView>().WithName("UpdateAiProvider");
        g.MapDelete("/providers/{id:guid}", DeleteAsync).Produces(StatusCodes.Status204NoContent).Produces(StatusCodes.Status409Conflict).WithName("DeleteAiProvider");
        g.MapPost("/providers/{id:guid}/test", TestAsync).Produces<ProviderView>(StatusCodes.Status202Accepted).WithName("TestAiProvider");
        g.MapPut("/routes", SetRoutesAsync).Validate<RoutesRequest>().Produces<List<RouteView>>().WithName("SetAiRoutes");
        g.MapPut("/settings", SetSettingsAsync).Validate<AiSettingsRequest>().Produces<AiSettingsView>().WithName("SetAiSettings");

        var skills = app.MapGroup("/api/admin/skills").WithTags("AI").RequireAuthorization(Policies.Admin).WithMetadata(new BodySizeLimit(MaxBodyBytes));
        skills.MapGet("/", ListSkillsAsync).Produces<List<SkillRow>>().WithName("ListSkills");
        skills.MapPost("/merge", MergeSkillsAsync).Validate<MergeSkillsRequest>().Produces<MergeSkillsResult>().WithName("MergeSkills");
        return app;
    }

    // ---- DTOs ------------------------------------------------------------------------------------

    public sealed record ProviderView(
        Guid Id, string Key, LlmProviderKind Kind, string BaseUrl, string Model, bool HasApiKey, LlmProviderDataPolicy DataPolicy,
        int Rpm, int Tpm, decimal CostInPer1M, decimal CostOutPer1M, bool Enabled, bool SupportsPattern, bool SupportsLengthLimits,
        bool UseBatchForBacklog, LlmProviderTestStatus TestStatus, string? TestMessage, DateTimeOffset? TestedAt, string? ExtraRequestJson);

    public sealed record RouteView(string Purpose, Guid ProviderId, Guid? FallbackProviderId);

    public sealed record SpendRow(string Key, decimal CostUsd, long InputTokens, long OutputTokens, int Calls, int Invalid);

    public sealed record AiSettingsView(decimal? MonthlyBudgetUsd, bool StrictRedaction);

    public sealed record AiOverview(
        List<ProviderView> Providers, List<RouteView> Routes, IReadOnlyList<string> Purposes, AiSettingsView Settings,
        decimal SpentThisMonthUsd, decimal SpentTodayUsd, List<SpendRow> ByPurpose, List<SpendRow> ByDay, List<SpendRow> ByProvider);

    public sealed record ProviderRequest(
        string Key, LlmProviderKind Kind, string BaseUrl, string Model, string? ApiKey, LlmProviderDataPolicy DataPolicy,
        int Rpm, int Tpm, decimal CostInPer1M, decimal CostOutPer1M, bool Enabled, bool SupportsPattern, bool SupportsLengthLimits,
        bool UseBatchForBacklog = false, string? ExtraRequestJson = null);

    public sealed record RoutesRequest(List<RouteView> Routes);

    public sealed record AiSettingsRequest(decimal? MonthlyBudgetUsd, bool StrictRedaction);

    public sealed record SkillRow(Guid Id, string Name, Guid? CanonicalId, int Candidates);

    public sealed record MergeSkillsRequest(Guid FromId, Guid IntoId);

    public sealed record MergeSkillsResult(int CandidatesUpdated);

    // ---- handlers --------------------------------------------------------------------------------

    private static async Task<IResult> OverviewAsync(AppDbContext db, ITenantContext tenant, IClock clock, CancellationToken ct)
    {
        var providers = await db.LlmProviders.AsNoTracking().OrderBy(p => p.Key).ToListAsync(ct);
        var routes = await db.LlmRoutes.AsNoTracking().OrderBy(r => r.Purpose).Select(r => new RouteView(r.Purpose, r.ProviderId, r.FallbackProviderId)).ToListAsync(ct);
        var org = await db.Organizations.AsNoTracking().Where(o => o.Id == tenant.OrgId).Select(o => o.SettingsJson).SingleAsync(ct);
        var settings = OrgSettings.FromJson(org);
        var now = clock.UtcNow;
        var monthStart = new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var dayStart = new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, TimeSpan.Zero);
        var since = dayStart.AddDays(-29) < monthStart ? dayStart.AddDays(-29) : monthStart;
        var usage = await db.LlmUsage.AsNoTracking().Where(u => u.At >= since)
            .Select(u => new { u.At, u.Purpose, u.ProviderKey, u.CostUsd, u.InputTokens, u.OutputTokens, u.Valid }).ToListAsync(ct);
        var month = usage.Where(u => u.At >= monthStart).ToList();
        SpendRow Row<T>(string key, IEnumerable<T> items, Func<T, decimal> cost, Func<T, int> input, Func<T, int> output, Func<T, bool> valid)
        {
            var list = items.ToList();
            return new SpendRow(key, list.Sum(cost), list.Sum(x => (long)input(x)), list.Sum(x => (long)output(x)), list.Count, list.Count(x => !valid(x)));
        }
        var byPurpose = month.GroupBy(u => u.Purpose).Select(g => Row(g.Key, g, x => x.CostUsd, x => x.InputTokens, x => x.OutputTokens, x => x.Valid)).OrderBy(r => r.Key).ToList();
        var byProvider = month.GroupBy(u => u.ProviderKey).Select(g => Row(g.Key, g, x => x.CostUsd, x => x.InputTokens, x => x.OutputTokens, x => x.Valid)).OrderBy(r => r.Key).ToList();
        var byDay = usage.Where(u => u.At >= dayStart.AddDays(-29)).GroupBy(u => u.At.UtcDateTime.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture))
            .Select(g => Row(g.Key, g, x => x.CostUsd, x => x.InputTokens, x => x.OutputTokens, x => x.Valid)).OrderBy(r => r.Key, StringComparer.Ordinal).ToList();
        return TypedResults.Ok(new AiOverview(providers.Select(View).ToList(), routes, LlmPurposes.All,
            new AiSettingsView(settings.AiMonthlyBudgetUsd, settings.AiStrictRedaction),
            month.Sum(u => u.CostUsd), month.Where(u => u.At >= dayStart).Sum(u => u.CostUsd), byPurpose, byDay, byProvider));
    }

    private static async Task<IResult> CreateAsync(ProviderRequest req, AppDbContext db, ITenantContext tenant, IIdGenerator ids, IClock clock,
        AuditLog audit, LlmSecrets secrets, HttpContext http, CancellationToken ct)
    {
        if (AdminEndpoints.StepUpMissing(http, clock) is { } stepUp) return stepUp;
        if (string.IsNullOrWhiteSpace(req.ApiKey)) return Invalid("apiKey", "Enter the API key.");
        var key = req.Key.Trim().ToLowerInvariant();
        if (await db.LlmProviders.AnyAsync(p => p.Key == key, ct)) return Invalid("key", "Another provider has this key.");
        var now = clock.UtcNow;
        var provider = new LlmProviderConfig
        {
            Id = ids.NewId(), OrgId = tenant.OrgId, Key = key, BaseUrl = req.BaseUrl.Trim(), Model = req.Model.Trim(), CreatedAt = now, UpdatedAt = now,
        };
        Apply(provider, req);
        provider.ApiKeyEncrypted = secrets.Protect(provider.OrgId, provider.Id, req.ApiKey.Trim());
        db.LlmProviders.Add(provider);
        audit.Record(AuditActions.AiProviderCreated, "llm_provider", provider.Id.ToString(),
            new { provider.Key, kind = provider.Kind.ToString(), provider.Model, dataPolicy = provider.DataPolicy.ToString(), extra = provider.ExtraRequestJson });
        await db.SaveChangesAsync(ct);
        return TypedResults.Created($"/api/admin/ai/providers/{provider.Id}", View(provider));
    }

    private static async Task<IResult> UpdateAsync(Guid id, ProviderRequest req, AppDbContext db, IClock clock, AuditLog audit, LlmSecrets secrets,
        HttpContext http, CancellationToken ct)
    {
        var provider = await db.LlmProviders.SingleOrDefaultAsync(p => p.Id == id, ct);
        if (provider is null) return TypedResults.NotFound();
        var key = req.Key.Trim().ToLowerInvariant();
        if (key != provider.Key && await db.LlmProviders.AnyAsync(p => p.Key == key && p.Id != id, ct)) return Invalid("key", "Another provider has this key.");
        // A new key, URL or a looser data policy changes where CV text goes: re-authentication needed.
        var extraBefore = provider.ExtraRequestJson;
        var extraAfter = string.IsNullOrWhiteSpace(req.ExtraRequestJson) ? null : ExtraRequestSettings.Parse(req.ExtraRequestJson)!.ToJsonString();
        var sensitive = !string.IsNullOrWhiteSpace(req.ApiKey) || req.BaseUrl.Trim() != provider.BaseUrl || extraAfter != extraBefore
                        || (req.DataPolicy == LlmProviderDataPolicy.NoTraining && provider.DataPolicy == LlmProviderDataPolicy.TrainingAllowed);
        if (sensitive && AdminEndpoints.StepUpMissing(http, clock) is { } stepUp) return stepUp;
        if (req.BaseUrl.Trim() != provider.BaseUrl && string.IsNullOrWhiteSpace(req.ApiKey))
            return Invalid("apiKey", "Enter the API key again when the base URL changes."); // the key must not follow to another host
        provider.Key = key;
        provider.BaseUrl = req.BaseUrl.Trim();
        provider.Model = req.Model.Trim();
        Apply(provider, req);
        var changed = db.Entry(provider).Properties.Where(p => p.IsModified).Select(p => p.Metadata.Name).ToList();
        if (!string.IsNullOrWhiteSpace(req.ApiKey))
        {
            provider.ApiKeyEncrypted = secrets.Protect(provider.OrgId, provider.Id, req.ApiKey.Trim());
            audit.Record(AuditActions.AiProviderKeyChanged, "llm_provider", provider.Id.ToString());
        }
        if (changed.Count > 0 || !string.IsNullOrWhiteSpace(req.ApiKey))
        {
            provider.UpdatedAt = clock.UtcNow;
            provider.TestStatus = LlmProviderTestStatus.Never;
            provider.TestMessage = null;
            audit.Record(AuditActions.AiProviderUpdated, "llm_provider", provider.Id.ToString(),
                extraAfter != extraBefore ? new { fields = changed, extraBefore, extraAfter } : new { fields = changed, extraBefore = (string?)null, extraAfter = (string?)null });
        }
        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(View(provider));
    }

    private static void Apply(LlmProviderConfig p, ProviderRequest req)
    {
        p.Kind = req.Kind;
        p.DataPolicy = req.DataPolicy;
        p.Rpm = req.Rpm;
        p.Tpm = req.Tpm;
        p.CostInPer1M = req.CostInPer1M;
        p.CostOutPer1M = req.CostOutPer1M;
        p.Enabled = req.Enabled;
        p.SupportsPattern = req.SupportsPattern;
        p.SupportsLengthLimits = req.SupportsLengthLimits;
        p.UseBatchForBacklog = req.UseBatchForBacklog && req.Kind == LlmProviderKind.Gemini; // ADR 0015: batch is Gemini-only
        // Stored compact; validated by the request validator (reserved keys refused).
        p.ExtraRequestJson = string.IsNullOrWhiteSpace(req.ExtraRequestJson) ? null : ExtraRequestSettings.Parse(req.ExtraRequestJson)!.ToJsonString();
    }

    /// <summary>
    /// Removes a provider and its stored key. Refused while a route uses it (choose another provider there first) or
    /// backlog batches refer to it (switch it off instead). Spending history keeps its name.
    /// </summary>
    private static async Task<IResult> DeleteAsync(Guid id, AppDbContext db, IClock clock, AuditLog audit, HttpContext http, CancellationToken ct)
    {
        var provider = await db.LlmProviders.SingleOrDefaultAsync(p => p.Id == id, ct);
        if (provider is null) return TypedResults.NotFound();
        if (AdminEndpoints.StepUpMissing(http, clock) is { } stepUp) return stepUp;
        var routed = await db.LlmRoutes.AsNoTracking().Where(r => r.ProviderId == id || r.FallbackProviderId == id).Select(r => r.Purpose).ToListAsync(ct);
        if (routed.Count > 0)
            return Problem(StatusCodes.Status409Conflict, "provider_in_use",
                $"{provider.Key} is chosen for: {string.Join(", ", routed)}. Choose another provider there first (Routing), then delete it.");
        if (await db.LlmBatches.AnyAsync(b => b.ProviderId == id, ct) || await db.LlmBatchItems.AnyAsync(i => i.ProviderId == id, ct))
            return Problem(StatusCodes.Status409Conflict, "provider_in_use", $"{provider.Key} has backlog batches on record. Switch it off instead.");
        db.LlmProviders.Remove(provider);
        audit.Record(AuditActions.AiProviderDeleted, "llm_provider", provider.Id.ToString(), new { provider.Key, kind = provider.Kind.ToString(), provider.Model });
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.ForeignKeyViolation })
        {
            return Problem(StatusCodes.Status409Conflict, "provider_in_use", $"{provider.Key} was put to use meanwhile. Reload and try again.");
        }
        return TypedResults.NoContent();
    }

    private static async Task<IResult> TestAsync(Guid id, AppDbContext db, PipelineScheduler scheduler, AuditLog audit, CancellationToken ct)
    {
        var provider = await db.LlmProviders.SingleOrDefaultAsync(p => p.Id == id, ct);
        if (provider is null) return TypedResults.NotFound();
        provider.TestStatus = LlmProviderTestStatus.Requested;
        provider.TestMessage = null;
        audit.Record(AuditActions.AiProviderTestRequested, "llm_provider", provider.Id.ToString());
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.SaveChangesAsync(ct);
        await scheduler.EnqueueAsync(PipelineKinds.LlmProviderTest, provider.Id, PipelinePriority.Live, ct);
        await tx.CommitAsync(ct);
        return TypedResults.Accepted($"/api/admin/ai/providers/{provider.Id}", View(provider));
    }

    private static async Task<IResult> SetRoutesAsync(RoutesRequest req, AppDbContext db, ITenantContext tenant, IClock clock, AuditLog audit,
        HttpContext http, CancellationToken ct)
    {
        var ids = req.Routes.SelectMany(r => new[] { r.ProviderId, r.FallbackProviderId ?? r.ProviderId }).Distinct().ToList();
        var known = await db.LlmProviders.AsNoTracking().Where(p => ids.Contains(p.Id)).Select(p => p.Id).ToListAsync(ct);
        if (ids.Except(known).Any()) return Invalid("routes", "Choose providers from the list.");
        var current = await db.LlmRoutes.ToListAsync(ct);
        var before = current.Select(r => new RouteView(r.Purpose, r.ProviderId, r.FallbackProviderId)).OrderBy(r => r.Purpose, StringComparer.Ordinal).ToList();
        var after = req.Routes.OrderBy(r => r.Purpose, StringComparer.Ordinal).ToList();
        if (before.SequenceEqual(after)) return TypedResults.Ok(after);
        // Routing decides where CV text goes: re-authentication needed, like the providers themselves.
        if (AdminEndpoints.StepUpMissing(http, clock) is { } stepUp) return stepUp;
        db.LlmRoutes.RemoveRange(current);
        await db.SaveChangesAsync(ct);
        foreach (var r in after)
            db.LlmRoutes.Add(new LlmRoute { OrgId = tenant.OrgId, Purpose = r.Purpose, ProviderId = r.ProviderId, FallbackProviderId = r.FallbackProviderId });
        audit.Record(AuditActions.AiRoutesChanged, "organization", tenant.OrgId.ToString(), new { before, after });
        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(after);
    }

    private static async Task<IResult> SetSettingsAsync(AiSettingsRequest req, AppDbContext db, ITenantContext tenant, AuditLog audit,
        HttpContext http, IClock clock, CancellationToken ct)
    {
        var org = await db.Organizations.SingleAsync(o => o.Id == tenant.OrgId, ct);
        var before = OrgSettings.FromJson(org.SettingsJson);
        // Turning strict redaction off sends more (current employers): re-authentication, like a looser data policy.
        if (before.AiStrictRedaction && !req.StrictRedaction && AdminEndpoints.StepUpMissing(http, clock) is { } stepUp) return stepUp;
        var after = before with { AiMonthlyBudgetUsd = req.MonthlyBudgetUsd, AiStrictRedaction = req.StrictRedaction };
        if (after.Validate() is { Count: > 0 } errors) return Invalid(errors.Keys.First(), errors.Values.First());
        org.SettingsJson = after.ToJson();
        audit.Record(AuditActions.AiSettingsChanged, "organization", org.Id.ToString(),
            new { budget = new { from = before.AiMonthlyBudgetUsd, to = after.AiMonthlyBudgetUsd }, strict = new { from = before.AiStrictRedaction, to = after.AiStrictRedaction } });
        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(new AiSettingsView(after.AiMonthlyBudgetUsd, after.AiStrictRedaction));
    }

    private static async Task<IResult> ListSkillsAsync(string? q, AppDbContext db, CancellationToken ct)
    {
        if (q is { Length: > 100 }) return Invalid("q", "At most 100 characters.");
        var query = db.Skills.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(q))
        {
            var pattern = "%" + q.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            query = query.Where(s => EF.Functions.ILike(s.Name, pattern));
        }
        var rows = await query.OrderBy(s => s.Name).Take(200)
            .Select(s => new SkillRow(s.Id, s.Name, s.CanonicalId, db.CandidateSkills.Count(c => c.SkillId == s.Id))).ToListAsync(ct);
        return TypedResults.Ok(rows);
    }

    private static async Task<IResult> MergeSkillsAsync(MergeSkillsRequest req, AppDbContext db, SkillCatalog skills, CandidateRecords records,
        AuditLog audit, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var affected = await skills.MergeAsync(req.FromId, req.IntoId, ct);
        if (affected is null) return Invalid("intoId", "Choose two different skills.");
        foreach (var candidate in affected.Distinct()) records.Outbox(candidate, SearchOp.Upsert);
        audit.Record(AuditActions.SkillsMerged, "skill", req.FromId.ToString(), new { into = req.IntoId, candidates = affected.Count });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return TypedResults.Ok(new MergeSkillsResult(affected.Distinct().Count()));
    }

    private static ProviderView View(LlmProviderConfig p) => new(
        p.Id, p.Key, p.Kind, p.BaseUrl, p.Model, p.ApiKeyEncrypted is not null, p.DataPolicy, p.Rpm, p.Tpm, p.CostInPer1M, p.CostOutPer1M,
        p.Enabled, p.SupportsPattern, p.SupportsLengthLimits, p.UseBatchForBacklog, p.TestStatus, p.TestMessage, p.TestedAt, p.ExtraRequestJson);

    // ---- validation ------------------------------------------------------------------------------

    public sealed class ProviderRequestValidator : AbstractValidator<ProviderRequest>
    {
        public ProviderRequestValidator()
        {
            RuleFor(x => x.Key).NotEmpty().MaximumLength(LlmProviderConfig.MaxKeyLength).Matches("^[A-Za-z0-9][A-Za-z0-9_-]*$")
                .WithMessage("Use letters, digits, '-' or '_'.");
            RuleFor(x => x.Kind).IsInEnum();
            RuleFor(x => x.DataPolicy).IsInEnum();
            RuleFor(x => x.BaseUrl).NotEmpty().MaximumLength(LlmProviderConfig.MaxUrlLength).Must(ValidBaseUrl)
                .WithMessage("Use an https:// URL without user name, query or fragment.");
            RuleFor(x => x.Model).NotEmpty().MaximumLength(LlmProviderConfig.MaxModelLength).Matches(@"^[A-Za-z0-9][A-Za-z0-9._:/@-]*$")
                .WithMessage("Use the model name as the provider writes it (letters, digits, . _ - : / @).");
            RuleFor(x => x.ApiKey).MaximumLength(512).Must(k => k is null || k.All(c => c > ' ' && c < 127))
                .WithMessage("The API key contains invalid characters.");
            RuleFor(x => x.Rpm).InclusiveBetween(1, 100_000);
            RuleFor(x => x.Tpm).InclusiveBetween(1_000, 100_000_000);
            RuleFor(x => x.CostInPer1M).InclusiveBetween(0, 1000).PrecisionScale(12, 6, true);
            RuleFor(x => x.CostOutPer1M).InclusiveBetween(0, 1000).PrecisionScale(12, 6, true);
            RuleFor(x => x).Custom((r, context) =>
            {
                if (ExtraRequestSettings.Validate(r.ExtraRequestJson, r.Kind) is { } problem) context.AddFailure("extraRequestJson", problem);
            });
        }

        /// <summary>
        /// https, no user info, query or fragment; a public DNS name, never an IP literal, localhost or a single-label
        /// (internal) host, so the setting cannot be used to probe services the Worker can reach (review L7).
        /// </summary>
        public static bool ValidBaseUrl(string url) =>
            Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(u.UserInfo)
            && string.IsNullOrEmpty(u.Query) && string.IsNullOrEmpty(u.Fragment) && u.HostNameType == UriHostNameType.Dns
            && u.Host.Contains('.', StringComparison.Ordinal) && !u.Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            && !u.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase) && !u.Host.EndsWith(".internal", StringComparison.OrdinalIgnoreCase);
    }

    public sealed class RoutesRequestValidator : AbstractValidator<RoutesRequest>
    {
        public RoutesRequestValidator()
        {
            RuleFor(x => x.Routes).NotNull().Must(r => r.Count <= LlmPurposes.All.Count)
                .Must(r => r.Select(x => x.Purpose).Distinct(StringComparer.Ordinal).Count() == r.Count).WithMessage("One route per purpose.");
            RuleForEach(x => x.Routes).ChildRules(r =>
            {
                r.RuleFor(x => x.Purpose).Must(p => LlmPurposes.All.Contains(p)).WithMessage("Unknown purpose.");
                r.RuleFor(x => x.ProviderId).NotEmpty();
                r.RuleFor(x => x.FallbackProviderId).Must((x, f) => f != x.ProviderId).WithMessage("The fallback must be another provider.");
            });
        }
    }

    public sealed class AiSettingsRequestValidator : AbstractValidator<AiSettingsRequest>
    {
        public AiSettingsRequestValidator() => RuleFor(x => x.MonthlyBudgetUsd).InclusiveBetween(0, 1_000_000).PrecisionScale(9, 2, true);
    }

    public sealed class MergeSkillsRequestValidator : AbstractValidator<MergeSkillsRequest>
    {
        public MergeSkillsRequestValidator()
        {
            RuleFor(x => x.FromId).NotEmpty();
            RuleFor(x => x.IntoId).NotEmpty().NotEqual(x => x.FromId).WithMessage("Choose two different skills.");
        }
    }
}
