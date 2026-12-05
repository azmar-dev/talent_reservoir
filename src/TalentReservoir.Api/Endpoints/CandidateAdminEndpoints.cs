using FluentValidation;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Api.Security;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Infrastructure.Candidates;
using TalentReservoir.Infrastructure.Persistence;
using static TalentReservoir.Api.Endpoints.EndpointHelpers;

namespace TalentReservoir.Api.Endpoints;

/// <summary>
/// Admin tools for candidate identity (doc 03 §5): identity conflicts, merge and split. All changes are audited.
/// The candidate screens themselves come with Phase 8.
/// </summary>
public static class CandidateAdminEndpoints
{
    public const int PageSize = 50;

    public static IEndpointRouteBuilder MapCandidateAdminEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin/candidates").WithTags("Candidates").RequireAuthorization(Policies.Admin)
            .WithMetadata(new BodySizeLimit(4 * 1024));
        g.MapGet("/conflicts", ListConflictsAsync).Produces<List<ConflictRow>>().WithName("ListCandidateConflicts");
        g.MapPost("/conflicts/{id:guid}/dismiss", DismissAsync).Produces(StatusCodes.Status204NoContent).WithName("DismissCandidateConflict");
        g.MapPost("/{id:guid}/merge", MergeAsync).Produces<CandidateSummary>().WithName("MergeCandidate");
        g.MapPost("/documents/{id:guid}/split", SplitAsync).Produces<CandidateSummary>().WithName("SplitCandidateDocument");
        g.MapPost("/{id:guid}/erase", EraseAsync).Validate<EraseRequest>().Produces(StatusCodes.Status204NoContent).WithName("EraseCandidate");
        g.MapGet("/{id:guid}", GetAsync).Produces<CandidateSummary>().WithName("GetCandidateSummary");
        return app;
    }

    private static async Task<IResult> ListConflictsAsync(AppDbContext db, string? status, CancellationToken ct)
    {
        var s = ConflictStatus.Open;
        if (status is not null && (!Enum.TryParse(status, ignoreCase: false, out s) || !Enum.IsDefined(s)))
            return Invalid("status", "Unknown status.");
        var rows = await db.CandidateConflicts.AsNoTracking().Where(c => c.Status == s)
            .OrderByDescending(c => c.CreatedAt).Take(PageSize)
            .Join(db.Candidates.AsNoTracking(), c => c.CandidateAId, a => a.Id, (c, a) => new { c, a })
            .Join(db.Candidates.AsNoTracking(), x => x.c.CandidateBId, b => b.Id, (x, b) => new ConflictRow(
                x.c.Id, x.c.DocumentId, x.c.Reason, x.c.Status.ToString(), x.a.Id, x.a.Code, x.a.FullName, b.Id, b.Code, b.FullName,
                x.c.CreatedAt, x.c.ResolvedAt))
            .ToListAsync(ct);
        return TypedResults.Ok(rows);
    }

    private static async Task<IResult> DismissAsync(Guid id, CandidateMergeService service, ICurrentRequest current, CancellationToken ct) =>
        await service.DismissConflictAsync(id, current.UserId, ct) switch
        {
            CandidateEditError.None => TypedResults.NoContent(),
            CandidateEditError.NotFound => TypedResults.NotFound(),
            _ => Problem(StatusCodes.Status409Conflict, "not_open", "Only open conflicts can be dismissed."),
        };

    private static async Task<IResult> MergeAsync(Guid id, MergeRequest request, IValidator<MergeRequest> validator, CandidateMergeService service,
        AppDbContext db, ICurrentRequest current, CancellationToken ct)
    {
        if (await validator.ValidateAsync(request, ct) is { IsValid: false } invalid) return TypedResults.ValidationProblem(invalid.ToDictionary());
        return await service.MergeAsync(id, request.IntoId, current.UserId, ct) switch
        {
            CandidateEditError.None => TypedResults.Ok(await SummaryAsync(db, request.IntoId, ct)),
            CandidateEditError.NotFound => TypedResults.NotFound(),
            CandidateEditError.SameCandidate => Invalid("intoId", "A candidate cannot be merged into itself."),
            _ => Problem(StatusCodes.Status409Conflict, "already_merged", "One of the candidates was already merged."),
        };
    }

    private static async Task<IResult> SplitAsync(Guid id, CandidateMergeService service, AppDbContext db, ICurrentRequest current, CancellationToken ct)
    {
        var (error, created) = await service.SplitAsync(id, current.UserId, ct);
        return error switch
        {
            CandidateEditError.None => TypedResults.Ok(await SummaryAsync(db, created!.Value, ct)),
            CandidateEditError.NotFound => TypedResults.NotFound(),
            _ => Problem(StatusCodes.Status409Conflict, "only_document", "The candidate has only this document."),
        };
    }

    /// <summary>
    /// The only hard delete of candidate data (doc 06 §8, rule 13): Admin, a fresh step-up, and the candidate's code
    /// typed back. Audited with codes, counts and a fixed reason only.
    /// </summary>
    private static async Task<IResult> EraseAsync(Guid id, EraseRequest request, HttpContext http, IClock clock, CandidateEraser eraser,
        AppDbContext db, ICurrentRequest current, CancellationToken ct)
    {
        if (AdminEndpoints.StepUpMissing(http, clock) is { } stepUp) return stepUp;
        var code = await db.Candidates.AsNoTracking().Where(c => c.Id == id).Select(c => c.Code).SingleOrDefaultAsync(ct);
        if (code is null) return TypedResults.NotFound();
        if (!string.Equals(code, request.Code.Trim(), StringComparison.OrdinalIgnoreCase))
            return Invalid("code", "Type the candidate's code exactly as shown.");
        var (error, _) = await eraser.EraseAsync(id, Enum.Parse<EraseReason>(request.Reason), current.UserId, ct);
        return error switch
        {
            EraseError.None => TypedResults.NoContent(),
            EraseError.NotFound => TypedResults.NotFound(),
            _ => Problem(StatusCodes.Status409Conflict, "merged", "This record was merged into another candidate: erase that candidate instead."),
        };
    }

    private static async Task<IResult> GetAsync(Guid id, AppDbContext db, CancellationToken ct) =>
        await db.Candidates.AsNoTracking().AnyAsync(c => c.Id == id, ct) ? TypedResults.Ok(await SummaryAsync(db, id, ct)) : TypedResults.NotFound();

    private static async Task<CandidateSummary> SummaryAsync(AppDbContext db, Guid id, CancellationToken ct)
    {
        var c = await db.Candidates.AsNoTracking().SingleAsync(x => x.Id == id, ct);
        var documents = await db.CvDocuments.AsNoTracking().Where(d => d.CandidateId == id).OrderBy(d => d.CreatedAt).Select(d => d.Id).ToListAsync(ct);
        var applications = await db.Applications.AsNoTracking().Where(a => a.CandidateId == id).OrderBy(a => a.ReceivedAt)
            .Select(a => new ApplicationRow(a.Id, a.JobId, a.DocumentId, a.Attribution.ToString(), a.Stage.ToString(), a.ReceivedAt,
                db.ApplicationMessages.Count(m => m.ApplicationId == a.Id),
                db.ApplicationMessages.Count(m => m.ApplicationId == a.Id && !m.FromCandidate)))
            .ToListAsync(ct);
        return new CandidateSummary(c.Id, c.Code, c.FullName, c.Status.ToString(), c.TimesReceived, [.. c.JobIds], c.PrimaryDocumentId,
            documents, applications, c.MergedIntoId, c.FirstSeenAt, c.LastSeenAt);
    }
}

public sealed record MergeRequest(Guid IntoId);

public sealed class MergeRequestValidator : AbstractValidator<MergeRequest>
{
    public MergeRequestValidator() => RuleFor(x => x.IntoId).NotEmpty();
}

/// <param name="Code">The candidate's code (C-000123), typed back to confirm.</param>
/// <param name="Reason">CandidateRequest, NoLongerNeeded, ReceivedInError or Other.</param>
public sealed record EraseRequest(string Code, string Reason);

public sealed class EraseRequestValidator : AbstractValidator<EraseRequest>
{
    public EraseRequestValidator()
    {
        RuleFor(x => x.Code).NotEmpty().MaximumLength(20);
        RuleFor(x => x.Reason).Must(r => Enum.GetNames<EraseReason>().Contains(r))
            .WithMessage("Choose a reason.");
    }
}

public sealed record ConflictRow(
    Guid Id, Guid DocumentId, string Reason, string Status, Guid CandidateAId, string CandidateACode, string? CandidateAName,
    Guid CandidateBId, string CandidateBCode, string? CandidateBName, DateTimeOffset CreatedAt, DateTimeOffset? ResolvedAt);

/// <param name="ThirdPartyMessages">Deliveries whose sender is not one of the candidate's emails: worth a look (review M5).</param>
public sealed record ApplicationRow(Guid Id, Guid? JobId, Guid DocumentId, string Attribution, string Stage, DateTimeOffset ReceivedAt, int Messages, int ThirdPartyMessages);

/// <summary>Admin view for identity work: codes and counts, no contact details.</summary>
public sealed record CandidateSummary(
    Guid Id, string Code, string? FullName, string Status, int TimesReceived, List<Guid> JobIds, Guid? PrimaryDocumentId,
    List<Guid> Documents, List<ApplicationRow> Applications, Guid? MergedIntoId, DateTimeOffset FirstSeenAt, DateTimeOffset LastSeenAt);
