using TalentReservoir.Application.Sorting;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Api.Security;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Candidates;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Candidates;
using TalentReservoir.Infrastructure.Files;
using TalentReservoir.Infrastructure.Jobs;
using TalentReservoir.Infrastructure.Persistence;
using static TalentReservoir.Api.Endpoints.EndpointHelpers;

namespace TalentReservoir.Api.Endpoints;

/// <summary>
/// The candidate screens (doc 08): profile, CV viewer, applications, emails, notes and activity; stage changes and
/// HiringManager suggestions; the unassigned inbox; job applicants; the dashboard. Access per doc 06 §6 (ADR 0014).
/// </summary>
public static class CandidateEndpoints
{
    public static IEndpointRouteBuilder MapCandidateEndpoints(this IEndpointRouteBuilder app)
    {
        var c = app.MapGroup("/api/candidates/{id:guid}").WithTags("Candidates").RequireAuthorization(Policies.SignedIn)
            .WithMetadata(new BodySizeLimit(16 * 1024));
        c.MapGet("", GetAsync).Produces<CandidateDetail>().WithName("GetCandidate");
        c.MapGet("/applications", ApplicationsAsync).Produces<List<CandidateApplicationRow>>().WithName("ListCandidateApplications");
        c.MapGet("/emails", EmailsAsync).Produces<List<EmailRow>>().WithName("ListCandidateEmails");
        c.MapGet("/notes", NotesAsync).Produces<List<NoteRow>>().WithName("ListCandidateNotes");
        c.MapPost("/notes", AddNoteAsync).Validate<NoteRequest>().Produces<NoteRow>(StatusCodes.Status201Created).WithName("AddCandidateNote");
        c.MapDelete("/notes/{noteId:guid}", DeleteNoteAsync).WithName("DeleteCandidateNote");
        c.MapGet("/documents/{documentId:guid}/pdf", PdfAsync).WithMetadata(new SandboxedFile()).WithName("GetCandidateCvPdf");

        var staff = c.MapGroup("").RequireAuthorization(Policies.RecruiterOrAdmin);
        staff.MapGet("/activity", ActivityAsync).Produces<List<ActivityRow>>().WithName("ListCandidateActivity");
        staff.MapPut("", UpdateAsync).Validate<CandidateEditRequest>().Produces<CandidateDetail>().WithName("UpdateCandidate");
        staff.MapPost("/fields/{field}/reset", ResetFieldAsync).Produces<CandidateDetail>().WithName("ResetCandidateField");
        staff.MapPost("/skills", AddSkillAsync).Validate<SkillRequest>().Produces<CandidateDetail>().WithName("AddCandidateSkill");
        staff.MapDelete("/skills/{skillId:guid}", RemoveSkillAsync).Produces<CandidateDetail>().WithName("RemoveCandidateSkill");
        staff.MapPost("/applications", AddToJobAsync).Validate<JobRef>().Produces<CandidateApplicationRow>(StatusCodes.Status201Created).WithName("AddCandidateToJob");

        var a = app.MapGroup("/api/applications").WithTags("Candidates").RequireAuthorization(Policies.SignedIn)
            .WithMetadata(new BodySizeLimit(4 * 1024));
        a.MapPost("/{id:guid}/suggestion", SuggestAsync).Validate<StageRequest>().WithName("SuggestApplicationStage");
        var aStaff = a.MapGroup("").RequireAuthorization(Policies.RecruiterOrAdmin);
        aStaff.MapPost("/{id:guid}/stage", SetStageAsync).Validate<StageRequest>().WithName("SetApplicationStage");
        aStaff.MapGet("/unassigned", InboxAsync).Produces<InboxPage>().WithName("ListUnassignedApplications");
        aStaff.MapPost("/bulk-assign", BulkAssignAsync).Validate<BulkAssignRequest>().Produces<BulkResult>().WithName("BulkAssignApplications");
        aStaff.MapPost("/bulk-accept", BulkAcceptAsync).Validate<BulkRequest>().Produces<BulkResult>().WithName("AcceptAttributionSuggestions");
        aStaff.MapPost("/{id:guid}/assign", AssignAsync).Validate<JobRef>().WithName("AssignApplication");

        app.MapGet("/api/jobs/{jobId:guid}/applicants", ApplicantsAsync).WithTags("Candidates").RequireAuthorization(Policies.SignedIn)
            .Produces<List<ApplicantRow>>().WithName("ListJobApplicants");
        app.MapGet("/api/dashboard", DashboardAsync).WithTags("Candidates").RequireAuthorization(Policies.SignedIn)
            .Produces<Dashboard>().WithName("GetDashboard");
        return app;
    }

    public sealed record NoteRequest(string Body);
    public sealed record SkillRequest(string Name);
    public sealed record JobRef(Guid JobId);

    public sealed record BulkAssignRequest(List<Guid> ApplicationIds, Guid JobId);

    public sealed record BulkRequest(List<Guid> ApplicationIds);
    public sealed record StageRequest(string Stage);
    public sealed record CandidateEditRequest(string? FullName, string? Headline, string? LocationCity, string? LocationCountry,
        decimal? YearsExperience, string? EducationLevel, string Status, string[]? Tags);

    public sealed record DashboardJob(Guid Id, string Code, string Title, int Applicants, int New, int Suggestions, DateTimeOffset? ClosesAt);
    public sealed record DashboardPipeline(int Pending, int Failed);
    public sealed record Dashboard(int ReceivedToday, int ReceivedWeek, int? Unassigned, int? Candidates, List<DashboardJob> OpenJobs, DashboardPipeline? Pipeline);

    private static JobViewer Viewer(HttpContext http, ICurrentRequest current) =>
        new(current.UserId ?? throw new InvalidOperationException("No signed-in user."), http.User.IsInRole(Roles.Admin) || http.User.IsInRole(Roles.Recruiter));

    private static Task<List<Guid>?> ScopeAsync(HttpContext http, ICurrentRequest current, CandidateWorkspace w, CancellationToken ct) =>
        w.JobScopeAsync(Viewer(http, current), ct);

    private static async Task<IResult> GetAsync(Guid id, HttpContext http, ICurrentRequest current, CandidateWorkspace w, CancellationToken ct) =>
        await w.GetAsync(id, await ScopeAsync(http, current, w, ct), ct) is { } detail ? TypedResults.Ok(detail) : TypedResults.NotFound();

    private static async Task<IResult> ApplicationsAsync(Guid id, HttpContext http, ICurrentRequest current, CandidateWorkspace w, CancellationToken ct)
    {
        var scope = await ScopeAsync(http, current, w, ct);
        if (!await w.CanSeeAsync(id, scope, ct)) return TypedResults.NotFound();
        return TypedResults.Ok(await w.ApplicationsAsync(id, scope, ct));
    }

    private static async Task<IResult> EmailsAsync(Guid id, HttpContext http, ICurrentRequest current, CandidateWorkspace w, CancellationToken ct)
    {
        var scope = await ScopeAsync(http, current, w, ct);
        if (!await w.CanSeeAsync(id, scope, ct)) return TypedResults.NotFound();
        return TypedResults.Ok(await w.EmailsAsync(id, scope, ct));
    }

    private static async Task<IResult> NotesAsync(Guid id, HttpContext http, ICurrentRequest current, CandidateWorkspace w, CancellationToken ct)
    {
        var scope = await ScopeAsync(http, current, w, ct);
        if (!await w.CanSeeAsync(id, scope, ct)) return TypedResults.NotFound();
        return TypedResults.Ok(await w.NotesAsync(id, current.UserId!.Value, http.User.IsInRole(Roles.Admin), ownOnly: scope is not null, ct));
    }

    private static async Task<IResult> AddNoteAsync(Guid id, NoteRequest req, HttpContext http, ICurrentRequest current, CandidateWorkspace w, CancellationToken ct)
    {
        if (!await w.CanSeeAsync(id, await ScopeAsync(http, current, w, ct), ct)) return TypedResults.NotFound();
        var note = await w.AddNoteAsync(id, current.UserId!.Value, req.Body, ct);
        return TypedResults.Created($"/api/candidates/{id}/notes/{note.Id}", note);
    }

    private static async Task<IResult> DeleteNoteAsync(Guid id, Guid noteId, HttpContext http, ICurrentRequest current, CandidateWorkspace w, CancellationToken ct)
    {
        if (!await w.CanSeeAsync(id, await ScopeAsync(http, current, w, ct), ct)) return TypedResults.NotFound();
        return await w.DeleteNoteAsync(id, noteId, current.UserId!.Value, http.User.IsInRole(Roles.Admin), ct) switch
        {
            WorkspaceError.None => TypedResults.NoContent(),
            WorkspaceError.Forbidden => Problem(StatusCodes.Status403Forbidden, "not_author", "Only the note's author or an Admin can delete it."),
            _ => TypedResults.NotFound(),
        };
    }

    /// <summary>The sanitized PDF of a CV version (rule 2: never the original). Opened by pdf.js in the app; audited.</summary>
    private static async Task<IResult> PdfAsync(Guid id, Guid documentId, HttpContext http, ICurrentRequest current, CandidateWorkspace w,
        FileStorage files, CancellationToken ct)
    {
        var (error, file) = await w.PdfAsync(id, documentId, await ScopeAsync(http, current, w, ct), ct);
        switch (error)
        {
            case WorkspaceError.FileGone:
                return Problem(StatusCodes.Status410Gone, "file_purged", "File removed by policy — data retained.");
            case not WorkspaceError.None:
                return TypedResults.NotFound();
        }
        var pdf = await files.OpenAsync(file!, "application/pdf", ct); // hot, or decompressed from the archive
        if (pdf is null) return Problem(StatusCodes.Status410Gone, "file_missing", "The file is missing from storage.");
        http.Response.RegisterForDisposeAsync(pdf);
        // An attachment, so a direct visit downloads instead of rendering; the app reads it with fetch.
        http.Response.Headers.ContentDisposition = "attachment; filename=\"cv.pdf\"";
        return TypedResults.Stream(pdf.Content, "application/pdf");
    }

    private static async Task<IResult> ActivityAsync(Guid id, CandidateWorkspace w, AppDbContext db, CancellationToken ct) =>
        await db.Candidates.AnyAsync(c => c.Id == id, ct) ? TypedResults.Ok(await w.ActivityAsync(id, ct)) : TypedResults.NotFound();

    private static async Task<IResult> Detail(Guid id, CandidateWorkspace w, WorkspaceError error, CancellationToken ct) => error switch
    {
        WorkspaceError.None => TypedResults.Ok(await w.GetAsync(id, null, ct)),
        WorkspaceError.Conflict => Problem(StatusCodes.Status409Conflict, "not_editable", "This change is not possible for this candidate."),
        _ => TypedResults.NotFound(),
    };

    private static async Task<IResult> UpdateAsync(Guid id, CandidateEditRequest req, CandidateWorkspace w, CancellationToken ct)
    {
        var edit = new CandidateEdit(req.FullName, req.Headline, req.LocationCity, req.LocationCountry, req.YearsExperience,
            req.EducationLevel is null ? null : Enum.Parse<EducationLevel>(req.EducationLevel), Enum.Parse<CandidateStatus>(req.Status), req.Tags ?? []);
        return await Detail(id, w, await w.UpdateAsync(id, edit, ct), ct);
    }

    private static async Task<IResult> ResetFieldAsync(Guid id, string field, CandidateWorkspace w, CancellationToken ct)
    {
        if (!ManualField.All.Contains(field)) return Invalid("field", "Unknown field.");
        return await Detail(id, w, await w.ResetFieldAsync(id, field, ct), ct);
    }

    private static async Task<IResult> AddSkillAsync(Guid id, SkillRequest req, CandidateWorkspace w, CancellationToken ct) =>
        await Detail(id, w, await w.AddSkillAsync(id, req.Name, ct), ct);

    private static async Task<IResult> RemoveSkillAsync(Guid id, Guid skillId, CandidateWorkspace w, CancellationToken ct) =>
        await Detail(id, w, await w.RemoveSkillAsync(id, skillId, ct), ct);

    private static async Task<IResult> AddToJobAsync(Guid id, JobRef req, CandidateWorkspace w, CancellationToken ct)
    {
        var (error, applicationId) = await w.AddToJobAsync(id, req.JobId, ct);
        return error switch
        {
            WorkspaceError.None => TypedResults.Created($"/api/candidates/{id}/applications",
                (await w.ApplicationsAsync(id, null, ct)).Single(x => x.Id == applicationId)),
            WorkspaceError.Conflict => Problem(StatusCodes.Status409Conflict, "already_applied", "This CV is already an application to this job."),
            WorkspaceError.NoDocument => Problem(StatusCodes.Status409Conflict, "no_cv", "This candidate has no CV to add."),
            _ => TypedResults.NotFound(),
        };
    }

    private static async Task<IResult> SetStageAsync(Guid id, StageRequest req, CandidateWorkspace w, CancellationToken ct)
    {
        var (error, _) = await w.SetStageAsync(id, Enum.Parse<ApplicationStage>(req.Stage), ct);
        return error switch
        {
            WorkspaceError.None => TypedResults.NoContent(),
            WorkspaceError.Conflict => Problem(StatusCodes.Status409Conflict, "stage_conflict", "Assign the application to a job first, or reload: it changed meanwhile."),
            _ => TypedResults.NotFound(),
        };
    }

    private static async Task<IResult> SuggestAsync(Guid id, StageRequest req, HttpContext http, ICurrentRequest current, CandidateWorkspace w, CancellationToken ct)
    {
        var error = await w.SuggestStageAsync(id, Enum.Parse<ApplicationStage>(req.Stage), current.UserId!.Value, await ScopeAsync(http, current, w, ct), ct);
        return error switch
        {
            WorkspaceError.None => TypedResults.NoContent(),
            WorkspaceError.Conflict => Problem(StatusCodes.Status409Conflict, "stage_conflict", "The application changed meanwhile; reload."),
            _ => TypedResults.NotFound(),
        };
    }

    /// <param name="filter">All (default), Backlog, Live or Suggested.</param>
    private static async Task<IResult> InboxAsync(CandidateWorkspace w, CancellationToken ct, string? filter = null, int offset = 0,
        InboxSort? sort = null, SortDirection? dir = null, string? q = null, Guid? source = null, DateOnly? from = null, DateOnly? to = null,
        string? city = null)
    {
        if (sort is { } s && !Enum.IsDefined(s) || dir is { } d && !Enum.IsDefined(d))
            return Problem(StatusCodes.Status400BadRequest, "invalid_sort", "Unknown sort.");
        if (q is { Length: > InboxQuery.MaxText }) return Problem(StatusCodes.Status400BadRequest, "invalid_query", $"Search for at most {InboxQuery.MaxText} characters.");
        if (city is { Length: > InboxQuery.MaxCity }) return Problem(StatusCodes.Status400BadRequest, "invalid_city", $"A city has at most {InboxQuery.MaxCity} characters.");
        if (from is { } a && to is { } b && a > b) return Problem(StatusCodes.Status400BadRequest, "invalid_dates", "The start date is after the end date.");
        return Enum.TryParse<InboxFilter>(filter ?? nameof(InboxFilter.All), ignoreCase: false, out var f) && Enum.IsDefined(f) && offset is >= 0 and <= 1_000_000
            ? TypedResults.Ok(await w.InboxAsync(f, offset, ct, sort, dir ?? SortDirection.Desc, new InboxQuery(q, source, from, to, city)))
            : Problem(StatusCodes.Status400BadRequest, "invalid_filter", "Unknown filter.");
    }

    private static async Task<IResult> BulkAssignAsync(BulkAssignRequest req, CandidateWorkspace w, CancellationToken ct) =>
        TypedResults.Ok(await w.AssignManyAsync(req.ApplicationIds, req.JobId, ct));

    private static async Task<IResult> BulkAcceptAsync(BulkRequest req, CandidateWorkspace w, CancellationToken ct) =>
        TypedResults.Ok(await w.AcceptSuggestionsAsync(req.ApplicationIds, ct));

    private static async Task<IResult> AssignAsync(Guid id, JobRef req, CandidateWorkspace w, CancellationToken ct)
    {
        var (error, _) = await w.AssignAsync(id, req.JobId, ct);
        return error switch
        {
            WorkspaceError.None => TypedResults.NoContent(),
            WorkspaceError.Conflict => Problem(StatusCodes.Status409Conflict, "already_assigned", "This application already has a job."),
            _ => TypedResults.NotFound(),
        };
    }

    private static async Task<IResult> ApplicantsAsync(Guid jobId, HttpContext http, ICurrentRequest current, JobService jobs, CandidateWorkspace w, CancellationToken ct)
    {
        if (!await jobs.Visible(Viewer(http, current)).AnyAsync(j => j.Id == jobId, ct)) return TypedResults.NotFound();
        return TypedResults.Ok(await w.ApplicantsAsync(jobId, ct));
    }

    /// <summary>Doc 08 dashboard. A HiringManager sees only their jobs; pipeline health is for Admins.</summary>
    private static async Task<IResult> DashboardAsync(HttpContext http, ICurrentRequest current, JobService jobs, CandidateWorkspace w,
        AppDbContext db, IClock clock, CancellationToken ct)
    {
        var viewer = Viewer(http, current);
        var scope = await w.JobScopeAsync(viewer, ct);
        var now = clock.UtcNow;
        var received = db.Applications.AsNoTracking().Where(a => scope == null || (a.JobId != null && scope.Contains(a.JobId.Value)));
        var today = await received.CountAsync(a => a.ReceivedAt >= now.AddDays(-1), ct);
        var week = await received.CountAsync(a => a.ReceivedAt >= now.AddDays(-7), ct);
        var open = await jobs.Visible(viewer).AsNoTracking().Where(j => j.Status == JobStatus.Open).OrderBy(j => j.ClosesAt == null).ThenBy(j => j.ClosesAt).ThenBy(j => j.Title)
            .Take(50)
            .Select(j => new DashboardJob(j.Id, j.Code, j.Title,
                db.Applications.Count(a => a.JobId == j.Id),
                db.Applications.Count(a => a.JobId == j.Id && a.Stage == ApplicationStage.New),
                db.Applications.Count(a => a.JobId == j.Id && a.SuggestedStage != null),
                j.ClosesAt))
            .ToListAsync(ct);
        int? unassigned = viewer.SeesAllJobs ? await w.InboxCountAsync(ct) : null;
        int? candidates = viewer.SeesAllJobs ? await db.Candidates.CountAsync(c => c.MergedIntoId == null, ct) : null;
        DashboardPipeline? pipeline = http.User.IsInRole(Roles.Admin)
            ? new DashboardPipeline(
                await db.PipelineJobs.CountAsync(j => j.Status == PipelineJobStatus.Pending || j.Status == PipelineJobStatus.Running, ct),
                await db.PipelineJobs.CountAsync(j => j.Status == PipelineJobStatus.Failed, ct))
            : null;
        return TypedResults.Ok(new Dashboard(today, week, unassigned, candidates, open, pipeline));
    }

    public sealed class NoteRequestValidator : AbstractValidator<NoteRequest>
    {
        public NoteRequestValidator() => RuleFor(x => x.Body).NotEmpty().MaximumLength(CandidateNote.MaxBodyLength)
            .Must(b => !string.IsNullOrWhiteSpace(b)).WithMessage("Write a note.");
    }

    public sealed class SkillRequestValidator : AbstractValidator<SkillRequest>
    {
        public SkillRequestValidator() => RuleFor(x => x.Name).NotEmpty().MaximumLength(Skill.MaxNameLength)
            .Must(n => SkillCatalog.Clean(n) is not null).WithMessage("Enter a skill name.");
    }

    public sealed class BulkAssignRequestValidator : AbstractValidator<BulkAssignRequest>
    {
        public BulkAssignRequestValidator()
        {
            RuleFor(x => x.JobId).NotEmpty();
            RuleFor(x => x.ApplicationIds).NotNull().Must(l => l.Count is > 0 and <= CandidateWorkspace.MaxBulk)
                .WithMessage($"Choose between 1 and {CandidateWorkspace.MaxBulk} applications.");
        }
    }

    public sealed class BulkRequestValidator : AbstractValidator<BulkRequest>
    {
        public BulkRequestValidator() => RuleFor(x => x.ApplicationIds).NotNull().Must(l => l.Count is > 0 and <= CandidateWorkspace.MaxBulk)
            .WithMessage($"Choose between 1 and {CandidateWorkspace.MaxBulk} applications.");
    }

    public sealed class JobRefValidator : AbstractValidator<JobRef>
    {
        public JobRefValidator() => RuleFor(x => x.JobId).NotEmpty();
    }

    public sealed class StageRequestValidator : AbstractValidator<StageRequest>
    {
        public StageRequestValidator() => RuleFor(x => x.Stage).NotEmpty().IsEnumName(typeof(ApplicationStage), caseSensitive: true);
    }

    public sealed class CandidateEditRequestValidator : AbstractValidator<CandidateEditRequest>
    {
        public CandidateEditRequestValidator()
        {
            RuleFor(x => x.FullName).MaximumLength(Candidate.MaxNameLength);
            RuleFor(x => x.Headline).MaximumLength(300);
            RuleFor(x => x.LocationCity).MaximumLength(120);
            RuleFor(x => x.LocationCountry).MaximumLength(120);
            RuleFor(x => x.YearsExperience).InclusiveBetween(0, 80).When(x => x.YearsExperience is not null);
            RuleFor(x => x.EducationLevel).IsEnumName(typeof(EducationLevel), caseSensitive: true).When(x => x.EducationLevel is not null);
            RuleFor(x => x.Status).NotEmpty().IsEnumName(typeof(CandidateStatus), caseSensitive: true);
            RuleFor(x => x.Tags).Must(t => t is null || t.Length <= Candidate.MaxTags).WithMessage($"Up to {Candidate.MaxTags} tags.");
            RuleForEach(x => x.Tags).NotEmpty().MaximumLength(Candidate.MaxTagLength);
        }
    }
}
