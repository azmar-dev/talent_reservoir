using FluentValidation;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Api.Security;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Scoring;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Candidates;
using TalentReservoir.Infrastructure.Jobs;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Scoring;
using TalentReservoir.Infrastructure.Security;
using static TalentReservoir.Api.Endpoints.EndpointHelpers;

namespace TalentReservoir.Api.Endpoints;

/// <summary>
/// Job fit (doc 04 §6): the stored breakdown, recruiter overrides (audited, recomputed from the breakdown) and "find
/// matches in reservoir" (deterministic, no LLM). AI output is advisory (rule 5).
/// </summary>
public static class ScoringEndpoints
{
    public const int MaxMatches = 100;

    public static IEndpointRouteBuilder MapScoringEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/jobs/{jobId:guid}").WithTags("Scoring").RequireAuthorization(Policies.SignedIn)
            .WithMetadata(new BodySizeLimit(16 * 1024));
        g.MapGet("/applications/{applicationId:guid}/fit", GetFitAsync).Produces<FitView>().WithName("GetApplicationFit");
        var staff = g.MapGroup("").RequireAuthorization(Policies.RecruiterOrAdmin);
        staff.MapPut("/applications/{applicationId:guid}/fit/criteria/{criterionId}", OverrideAsync).Validate<OverrideRequest>()
            .Produces<FitView>().WithName("OverrideFitCriterion");
        staff.MapGet("/matches", MatchesAsync).Produces<List<ReservoirMatch>>().WithName("FindReservoirMatches");
        return app;
    }

    public sealed record FitView(Guid ApplicationId, int? Score, int? Rating, bool KnockoutFailed, int? RubricVersion, int CurrentRubricVersion,
        string? Model, string? PromptVersion, DateTimeOffset? ScoredAt, FitBreakdown? Breakdown);

    public sealed record OverrideRequest(string Status, string? Note);

    private static JobViewer Viewer(HttpContext http, ICurrentRequest current) =>
        new(current.UserId ?? throw new InvalidOperationException("No signed-in user."), http.User.IsInRole(Roles.Admin) || http.User.IsInRole(Roles.Recruiter));

    private static async Task<IResult> GetFitAsync(Guid jobId, Guid applicationId, HttpContext http, ICurrentRequest current, JobService jobs,
        AppDbContext db, CancellationToken ct)
    {
        var job = await jobs.Visible(Viewer(http, current)).AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null) return TypedResults.NotFound();
        var application = await db.Applications.AsNoTracking().SingleOrDefaultAsync(a => a.Id == applicationId && a.JobId == jobId, ct);
        return application is null ? TypedResults.NotFound() : TypedResults.Ok(View(application, job.RubricVersion));
    }

    private static async Task<IResult> OverrideAsync(Guid jobId, Guid applicationId, string criterionId, OverrideRequest req, HttpContext http,
        ICurrentRequest current, JobService jobs, AppDbContext db, AuditLog audit, CandidateRecords records, IClock clock, CancellationToken ct)
    {
        var job = await jobs.Visible(Viewer(http, current)).AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null) return TypedResults.NotFound();
        var application = await db.Applications.SingleOrDefaultAsync(a => a.Id == applicationId && a.JobId == jobId, ct);
        if (application is null) return TypedResults.NotFound();
        var breakdown = FitBreakdown.FromJson(application.FitBreakdownJson);
        var index = breakdown?.Criteria.FindIndex(c => c.Id == criterionId) ?? -1;
        if (breakdown is null || index < 0) return Problem(StatusCodes.Status409Conflict, "not_scored", "This criterion has not been scored yet.");

        var before = breakdown.Criteria[index];
        var note = string.IsNullOrWhiteSpace(req.Note) ? null : req.Note.Trim();
        breakdown.Criteria[index] = before with { Status = req.Status, Source = CriterionSource.Manual, Note = note, By = current.UserId, Evidence = note ?? before.Evidence };
        breakdown.Recompute();
        ApplicationScorer.Store(application, breakdown, clock.UtcNow);
        application.ScoredModel = breakdown.Model; // an override keeps the AI provenance of the rest
        audit.Record(AuditActions.FitCriterionOverridden, "application", application.Id.ToString(),
            new { criterion = criterionId, from = before.Status, to = req.Status, fromSource = before.Source, score = breakdown.Score });
        records.Outbox(application.CandidateId, SearchOp.Upsert);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            return Problem(StatusCodes.Status409Conflict, "fit_changed", "The score changed while you were editing. Reload and try again.");
        }
        return TypedResults.Ok(View(application, job.RubricVersion));
    }

    private static async Task<IResult> MatchesAsync(Guid jobId, int? limit, HttpContext http, ICurrentRequest current, JobService jobs,
        ReservoirMatcher matcher, CancellationToken ct)
    {
        if (limit is < 1 or > MaxMatches) return Invalid("limit", $"1 to {MaxMatches}.");
        var job = await jobs.Visible(Viewer(http, current)).AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null) return TypedResults.NotFound();
        return TypedResults.Ok(await matcher.FindAsync(Rubric.FromJson(job.RubricJson), limit ?? 25, ct));
    }

    private static FitView View(Domain.Candidates.JobApplication a, int currentVersion) => new(
        a.Id, a.FitScore, a.FitRating, a.KnockoutFailed, a.ScoredWithRubricVersion, currentVersion, a.ScoredModel, a.ScoredPromptVersion, a.ScoredAt,
        FitBreakdown.FromJson(a.FitBreakdownJson));

    public sealed class OverrideRequestValidator : AbstractValidator<OverrideRequest>
    {
        public OverrideRequestValidator()
        {
            RuleFor(x => x.Status).Must(s => CriterionStatus.All.Contains(s)).WithMessage("Choose met, partial, unmet or unknown.");
            RuleFor(x => x.Note).MaximumLength(200).Must(n => n is null || !n.Any(char.IsControl)).WithMessage("Remove line breaks and control characters.");
        }
    }
}
