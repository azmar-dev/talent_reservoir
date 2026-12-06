using TalentReservoir.Application.Sorting;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Api.Security;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Social;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Identity;
using TalentReservoir.Infrastructure.Jobs;
using TalentReservoir.Infrastructure.Organizations;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Pipeline;
using static TalentReservoir.Api.Endpoints.EndpointHelpers;

namespace TalentReservoir.Api.Endpoints;

/// <summary>Jobs, rubrics and job codes (doc 10 Phase 2; roles per doc 06 §6).</summary>
public static class JobEndpoints
{
    public static IEndpointRouteBuilder MapJobEndpoints(this IEndpointRouteBuilder app)
    {
        var jobs = app.MapGroup("/api/jobs").WithTags("Jobs").RequireAuthorization(Policies.SignedIn)
            .WithMetadata(new BodySizeLimit(MaxBodyBytes));

        // Everyone signed in may read, limited to the jobs they can see (Hiring managers: assigned jobs only).
        jobs.MapGet("/", ListAsync).Produces<List<JobSummary>>().WithName("ListJobs");
        jobs.MapGet("/{id:guid}", GetAsync).Produces<JobDetail>().WithName("GetJob");

        // Creating and changing jobs: Recruiters and Admins.
        var staff = jobs.MapGroup("").RequireAuthorization(Policies.RecruiterOrAdmin);
        staff.MapPost("/", CreateAsync).Validate<CreateJobRequest>().Produces<JobDetail>(StatusCodes.Status201Created).WithName("CreateJob");
        staff.MapPut("/{id:guid}", UpdateAsync).Validate<JobRequest>().Produces<JobDetail>().WithName("UpdateJob");
        staff.MapPut("/{id:guid}/rubric", SaveRubricAsync).Validate<RubricRequest>().Produces<JobDetail>().WithName("SaveJobRubric");
        staff.MapPost("/{id:guid}/status", ChangeStatusAsync).Validate<StatusRequest>().Produces<JobDetail>().WithName("ChangeJobStatus");
        staff.MapGet("/{id:guid}/access", GetAccessAsync).Produces<JobAccess>().WithName("GetJobAccess");
        staff.MapPut("/{id:guid}/access", SetAccessAsync).Validate<AccessRequest>().WithName("SetJobAccess");
        staff.MapPost("/match-subject", MatchSubjectAsync).Validate<SubjectRequest>().Produces<List<SubjectMatch>>().WithName("MatchJobSubject");
        // "Write with AI" (ADR 0024): the Worker answers (the API has no egress); the form polls.
        staff.MapPost("/text-drafts", RequestTextDraftAsync).Validate<TextDraftRequest>().Produces<TextDraftView>(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status409Conflict).Produces(StatusCodes.Status429TooManyRequests).WithName("RequestJobTextDraft");
        staff.MapGet("/text-drafts/{id:guid}", GetTextDraftAsync).Produces<TextDraftView>().WithName("GetJobTextDraft");
        return app;
    }

    /// <summary>Job requests are small (a full rubric is a few KB): 256 KB is ample (review L5).</summary>
    public const long MaxBodyBytes = 256 * 1024;


    private static JobViewer Viewer(HttpContext http, ICurrentRequest current) =>
        new(current.UserId ?? throw new InvalidOperationException("No signed-in user."),
            http.User.IsInRole(Roles.Admin) || http.User.IsInRole(Roles.Recruiter));

    /// <param name="company">A company's id, or "group" for group-wide jobs only (ADR 0026).</param>
    private static async Task<IResult> ListAsync(JobStatus? status, string? q, HttpContext http, ICurrentRequest current, JobService jobs,
        CompanyDirectory companies, CancellationToken ct, JobSort? sort = null, SortDirection? dir = null, string? company = null)
    {
        Guid? companyFilter = null;
        if (company is "group") companyFilter = Guid.Empty;
        else if (company is not null)
        {
            if (!Guid.TryParse(company, out var cid)) return Invalid("company", "A company id, or \"group\".");
            companyFilter = cid;
        }
        if (q is { Length: > 100 }) return Invalid("q", "At most 100 characters.");
        if (sort is { } s && !Enum.IsDefined(s)) return Invalid("sort", "Unknown sort.");
        if (dir is { } d && !Enum.IsDefined(d)) return Invalid("dir", "Unknown direction.");
        var list = await jobs.ListAsync(Viewer(http, current), status, q, ct, sort ?? JobSort.Code, dir ?? SortDirection.Desc, companyFilter);
        var names = await companies.NamesAsync(ct);
        return TypedResults.Ok(list.Select(j => JobSummary.From(j, names)).ToList());
    }

    private static async Task<IResult> GetAsync(Guid id, HttpContext http, ICurrentRequest current, JobService jobs, AppDbContext db, CancellationToken ct)
    {
        var job = await jobs.GetAsync(Viewer(http, current), id, ct);
        return job is null ? TypedResults.NotFound() : TypedResults.Ok(await DetailAsync(job, db, ct));
    }

    private static async Task<IResult> CreateAsync(CreateJobRequest req, JobService jobs, AppDbContext db, CancellationToken ct)
    {
        var result = await jobs.CreateAsync(req.ToInput(), req.Legacy, req.CompanyId, ct);
        if (result.Outcome == JobOutcome.InvalidCompany) return Invalid("companyId", "Choose an existing company that is not archived, or the whole group.");
        return TypedResults.Created($"/api/jobs/{result.Job!.Id}", await DetailAsync(result.Job, db, ct));
    }

    private static async Task<IResult> UpdateAsync(Guid id, JobRequest req, JobService jobs, AppDbContext db, CancellationToken ct)
    {
        if (await db.Jobs.AsNoTracking().Where(j => j.Id == id).Select(j => (bool?)j.IsLegacy).SingleOrDefaultAsync(ct) is not { } legacy)
            return TypedResults.NotFound();
        if (legacy && (req.OpensAt is null || req.ClosesAt is null))
            return Invalid("opensAt", "A legacy job needs the date range it covered.");
        return await ResultAsync(await jobs.UpdateAsync(id, req.ToInput(), ct), db, ct);
    }

    private static async Task<IResult> SaveRubricAsync(Guid id, RubricRequest req, JobService jobs, AppDbContext db, CancellationToken ct) =>
        await ResultAsync(await jobs.SaveRubricAsync(id, req.BaseVersion, req.Rubric, ct), db, ct);

    private static async Task<IResult> ChangeStatusAsync(Guid id, StatusRequest req, JobService jobs, AppDbContext db, CancellationToken ct) =>
        await ResultAsync(await jobs.ChangeStatusAsync(id, req.Status, ct), db, ct);

    private static async Task<IResult> GetAccessAsync(Guid id, JobService jobs, AppDbContext db, UserDirectory directory, CancellationToken ct)
    {
        if (!await db.Jobs.AnyAsync(j => j.Id == id, ct)) return TypedResults.NotFound();
        var assigned = await jobs.HiringManagersAsync(id, ct);
        var roles = await directory.RolesByUserAsync(ct);
        var managers = await directory.Users.AsNoTracking().Where(u => u.IsActive).OrderBy(u => u.DisplayName).ToListAsync(ct);
        var available = managers.Where(u => roles.GetValueOrDefault(u.Id) == Roles.HiringManager)
            .Select(u => new HiringManagerOption(u.Id, u.DisplayName, u.Email!)).ToList();
        // Assigned people who are no longer active Hiring managers, so the editor can show and remove them.
        var stale = assigned.Except(available.Select(a => a.Id)).ToList();
        var ineligible = await directory.Users.AsNoTracking().Where(u => stale.Contains(u.Id))
            .Select(u => new HiringManagerOption(u.Id, u.DisplayName, u.Email!)).ToListAsync(ct);
        return TypedResults.Ok(new JobAccess(assigned, available, ineligible));
    }

    private static async Task<IResult> SetAccessAsync(Guid id, AccessRequest req, JobService jobs, CancellationToken ct) =>
        (await jobs.SetHiringManagersAsync(id, req.UserIds, ct)).Outcome switch
        {
            JobOutcome.NotFound => TypedResults.NotFound(),
            JobOutcome.InvalidUsers => Invalid("userIds", "Choose active users with the Hiring manager role."),
            _ => TypedResults.NoContent(),
        };

    private static async Task<IResult> RequestTextDraftAsync(TextDraftRequest req, AppDbContext db, ITenantContext tenant, ICurrentRequest current,
        IIdGenerator ids, IClock clock, PipelineScheduler scheduler, CancellationToken ct)
    {
        var user = current.UserId ?? throw new InvalidOperationException("No signed-in user.");
        var now = clock.UtcNow;
        // One transaction, serialized per person: parallel requests cannot all pass the limit (review M2), and the
        // row and its queued job are stored together (review L1).
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await JobTextDraftLock.LockUserAsync(db, user, ct);
        // One draft at a time per person; an older one the form has given up on is let go.
        var stale = now - JobTextDraft.MaxWait;
        if (await db.JobTextDrafts.AnyAsync(d => d.RequestedBy == user && d.Status == JobTextDraftStatus.Pending && d.CreatedAt > stale, ct))
            return Problem(StatusCodes.Status409Conflict, "draft_running", "The AI is still writing your previous draft. Wait for it to finish.");
        var since = now.AddHours(-1);
        if (await db.JobTextDrafts.CountAsync(d => d.RequestedBy == user && d.CreatedAt >= since, ct) >= JobTextDraft.HourlyLimit)
            return Problem(StatusCodes.Status429TooManyRequests, "draft_quota", $"You can ask the AI for {JobTextDraft.HourlyLimit} drafts an hour. Try again later.");
        await db.JobTextDrafts.Where(d => d.RequestedBy == user && d.Status == JobTextDraftStatus.Pending)
            .ExecuteUpdateAsync(u => u.SetProperty(d => d.Status, JobTextDraftStatus.Failed).SetProperty(d => d.Error, "Replaced by a newer request."), ct);
        var draft = new JobTextDraft
        {
            Id = ids.NewId(), OrgId = tenant.OrgId, RequestedBy = user, Language = req.Language, Title = req.Title.Trim(),
            Department = Blank(req.Department), Location = Blank(req.Location), EmploymentType = req.EmploymentType, Seniority = req.Seniority,
        };
        db.JobTextDrafts.Add(draft);
        await db.SaveChangesAsync(ct);
        await scheduler.EnqueueAsync(PipelineKinds.JobTextDraft, draft.Id, PipelinePriority.Live, ct);
        await tx.CommitAsync(ct);
        return TypedResults.Json(TextDraftView.From(draft), statusCode: StatusCodes.Status202Accepted);
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    /// <summary>Only the person who asked reads a draft; anyone else gets 404.</summary>
    private static async Task<IResult> GetTextDraftAsync(Guid id, AppDbContext db, ICurrentRequest current, CancellationToken ct)
    {
        var draft = await db.JobTextDrafts.AsNoTracking().SingleOrDefaultAsync(d => d.Id == id && d.RequestedBy == current.UserId, ct);
        return draft is null ? TypedResults.NotFound() : TypedResults.Ok(TextDraftView.From(draft));
    }

    private static async Task<IResult> MatchSubjectAsync(SubjectRequest req, JobService jobs, CancellationToken ct)
    {
        var resolved = await jobs.ResolveAsync(req.Subject, ct);
        return TypedResults.Ok(resolved.Select(r => new SubjectMatch(r.Found, r.JobId, r.JobCode, r.Title, r.Status, r.Match)).ToList());
    }

    private static async Task<IResult> ResultAsync(JobResult result, AppDbContext db, CancellationToken ct) => result.Outcome switch
    {
        JobOutcome.Ok => TypedResults.Ok(await DetailAsync(result.Job!, db, ct)),
        JobOutcome.NotFound => TypedResults.NotFound(),
        JobOutcome.NotEditable => Problem(StatusCodes.Status409Conflict, "job_archived", "Archived jobs can't be changed. Restore the job first."),
        JobOutcome.StaleRubric => Problem(StatusCodes.Status409Conflict, "rubric_stale",
            "Someone else saved this rubric meanwhile. Reload to see their version, then make your change again."),
        JobOutcome.InvalidMove => Problem(StatusCodes.Status409Conflict, "invalid_status", "The job can't move to that status from its current one."),
        _ => Problem(StatusCodes.Status400BadRequest, "invalid", "The request was not valid."),
    };

    /// <summary>The job with its owner's careers email: the company's, or the group's (ADR 0026).</summary>
    private static async Task<JobDetail> DetailAsync(Job job, AppDbContext db, CancellationToken ct)
    {
        var brand = await CompanyDirectory.BrandAsync(db, job.OrgId, job.CompanyId, ct);
        return JobDetail.From(job, brand.CareersEmail, job.CompanyId is null ? null : brand.DisplayName);
    }

    // ---- DTOs ------------------------------------------------------------------------------------

    /// <param name="CompanyId">Null for a group-wide job.</param>
    public sealed record JobSummary(Guid Id, string Code, string Title, string? Department, string? Location, JobStatus Status,
        bool IsLegacy, DateTimeOffset? OpensAt, DateTimeOffset? ClosesAt, DateTimeOffset CreatedAt, DateTimeOffset? UpdatedAt,
        Guid? CompanyId, string? CompanyName)
    {
        public static JobSummary From(Job j, IReadOnlyDictionary<Guid, string> companies) =>
            new(j.Id, j.Code, j.Title, j.Department, j.Location, j.Status, j.IsLegacy, j.OpensAt, j.ClosesAt, j.CreatedAt, j.UpdatedAt,
                j.CompanyId, j.CompanyId is { } c ? companies.GetValueOrDefault(c) : null);
    }

    public sealed record JobDetail(Guid Id, string Code, string Title, string? Department, string? Location,
        EmploymentType? EmploymentType, Seniority? Seniority, string? DescriptionMd, string? RequirementsMd,
        JobStatus Status, bool IsLegacy, DateTimeOffset? OpensAt, DateTimeOffset? ClosesAt, List<string> LegacyAliases,
        Rubric Rubric, int RubricVersion, bool Editable, List<JobStatus> NextStatuses,
        string ApplySubject, string? CareersEmail, DateTimeOffset CreatedAt, DateTimeOffset? UpdatedAt, Guid? CompanyId, string? CompanyName)
    {
        public static JobDetail From(Job j, string? careersEmail, string? companyName)
        {
            var rubric = Rubric.FromJson(j.RubricJson);
            rubric.Version = j.RubricVersion;
            return new(j.Id, j.Code, j.Title, j.Department, j.Location, j.EmploymentType, j.Seniority, j.DescriptionMd, j.RequirementsMd,
                j.Status, j.IsLegacy, j.OpensAt, j.ClosesAt, j.LegacyAliases, rubric, j.RubricVersion, JobLifecycle.IsEditable(j),
                [.. JobLifecycle.NextStatuses(j)], $"{j.Code} – {j.Title}", careersEmail, j.CreatedAt, j.UpdatedAt, j.CompanyId, companyName);
        }
    }

    public record JobRequest(string Title, string? Department, string? Location, EmploymentType? EmploymentType, Seniority? Seniority,
        string? DescriptionMd, string? RequirementsMd, DateTimeOffset? OpensAt, DateTimeOffset? ClosesAt, List<string>? LegacyAliases)
    {
        public JobInput ToInput() => new(Title, Department, Location, EmploymentType, Seniority, DescriptionMd, RequirementsMd, OpensAt, ClosesAt, LegacyAliases);
    }

    /// <summary>A new job starts as a Draft, or as a Legacy job (for backlog attribution) when <c>Legacy</c> is set.</summary>
    public sealed record CreateJobRequest(string Title, string? Department, string? Location, EmploymentType? EmploymentType, Seniority? Seniority,
        string? DescriptionMd, string? RequirementsMd, DateTimeOffset? OpensAt, DateTimeOffset? ClosesAt, List<string>? LegacyAliases, bool Legacy,
        Guid? CompanyId = null)
        : JobRequest(Title, Department, Location, EmploymentType, Seniority, DescriptionMd, RequirementsMd, OpensAt, ClosesAt, LegacyAliases);

    public sealed record RubricRequest(int BaseVersion, Rubric Rubric);
    public sealed record StatusRequest(JobStatus Status);
    public sealed record AccessRequest(List<Guid> UserIds);
    public sealed record JobAccess(List<Guid> Assigned, List<HiringManagerOption> Available, List<HiringManagerOption> Ineligible);
    public sealed record HiringManagerOption(Guid Id, string DisplayName, string Email);
    public sealed record SubjectRequest(string Subject);

    /// <summary>What the AI drafts from, and the language to write in ("en", "ar" or "ckb").</summary>
    public sealed record TextDraftRequest(string Title, string? Department, string? Location, EmploymentType? EmploymentType, Seniority? Seniority, string Language);

    /// <summary>Pending until the Worker answers; then Ready with the texts (and who wrote them), or Failed with a reason.</summary>
    /// <param name="RemovedLines">Lines of the answer left out because they named a protected attribute (rule 4).</param>
    public sealed record TextDraftView(Guid Id, JobTextDraftStatus Status, string? DescriptionMd, string? RequirementsMd, int RemovedLines, string? Model,
        string? PromptVersion, string? Error)
    {
        public static TextDraftView From(JobTextDraft d) => new(d.Id, d.Status, d.DescriptionMd, d.RequirementsMd, d.RemovedLines, d.Model, d.PromptVersion, d.Error);
    }
    public sealed record SubjectMatch(string Found, Guid JobId, string JobCode, string Title, JobStatus Status, JobMatch Match);

    // ---- validation ------------------------------------------------------------------------------

    private static void JobFields<T>(AbstractValidator<T> v) where T : JobRequest
    {
        v.RuleFor(x => x.Title).NotEmpty().MaximumLength(200).Must(NoControl).WithMessage("Remove line breaks from the title.");
        v.RuleFor(x => x.Department).MaximumLength(100).Must(NoControl).WithMessage("Remove line breaks.");
        v.RuleFor(x => x.Location).MaximumLength(100).Must(NoControl).WithMessage("Remove line breaks.");
        v.RuleFor(x => x.EmploymentType).IsInEnum();
        v.RuleFor(x => x.Seniority).IsInEnum();
        v.RuleFor(x => x.DescriptionMd).MaximumLength(20_000);
        v.RuleFor(x => x.RequirementsMd).MaximumLength(20_000);
        v.RuleFor(x => x.ClosesAt).GreaterThanOrEqualTo(x => x.OpensAt).When(x => x.OpensAt is not null && x.ClosesAt is not null)
            .WithMessage("The closing date must be on or after the opening date.");
        v.RuleFor(x => x.LegacyAliases).Must(a => a is null || a.Count <= Job.MaxAliases).WithMessage($"At most {Job.MaxAliases} subject phrases.");
        v.RuleForEach(x => x.LegacyAliases).NotEmpty().MaximumLength(Job.MaxAliasLength).Must(NoControl).WithMessage("Remove line breaks.");
    }

    private static bool NoControl(string? s) => s is null || !s.Any(char.IsControl);

    public sealed class JobRequestValidator : AbstractValidator<JobRequest>
    {
        public JobRequestValidator() => JobFields(this);
    }

    public sealed class CreateJobRequestValidator : AbstractValidator<CreateJobRequest>
    {
        public CreateJobRequestValidator()
        {
            JobFields(this);
            RuleFor(x => x.OpensAt).NotNull().When(x => x.Legacy).WithMessage("A legacy job needs the date range it covered.");
            RuleFor(x => x.ClosesAt).NotNull().When(x => x.Legacy).WithMessage("A legacy job needs the date range it covered.");
        }
    }

    public sealed class RubricRequestValidator : AbstractValidator<RubricRequest>
    {
        public RubricRequestValidator()
        {
            RuleFor(x => x.BaseVersion).GreaterThanOrEqualTo(1);
            RuleFor(x => x.Rubric).NotNull().Custom((rubric, ctx) =>
            {
                if (rubric is null) return;
                foreach (var (field, message) in rubric.Validate())
                    ctx.AddFailure("rubric." + field, message);
            });
        }
    }

    public sealed class StatusRequestValidator : AbstractValidator<StatusRequest>
    {
        public StatusRequestValidator() => RuleFor(x => x.Status).IsInEnum();
    }

    public sealed class AccessRequestValidator : AbstractValidator<AccessRequest>
    {
        public AccessRequestValidator() => RuleFor(x => x.UserIds).NotNull().Must(u => u.Count <= 100).WithMessage("At most 100 people.");
    }

    public sealed class TextDraftRequestValidator : AbstractValidator<TextDraftRequest>
    {
        public TextDraftRequestValidator()
        {
            RuleFor(x => x.Title).NotEmpty().MaximumLength(200).Must(NoControl).WithMessage("Remove line breaks from the title.");
            RuleFor(x => x.Department).MaximumLength(100).Must(NoControl).WithMessage("Remove line breaks.");
            RuleFor(x => x.Location).MaximumLength(100).Must(NoControl).WithMessage("Remove line breaks.");
            RuleFor(x => x.EmploymentType).IsInEnum();
            RuleFor(x => x.Seniority).IsInEnum();
            RuleFor(x => x.Language).Must(PostRules.IsLanguage).WithMessage("Choose English, Arabic or Kurdish.");
        }
    }

    public sealed class SubjectRequestValidator : AbstractValidator<SubjectRequest>
    {
        public SubjectRequestValidator() => RuleFor(x => x.Subject).NotEmpty().MaximumLength(1000);
    }
}
