using FluentValidation;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Api.Security;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Social;
using TalentReservoir.Infrastructure.Configuration;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Social;
using static TalentReservoir.Api.Endpoints.EndpointHelpers;

namespace TalentReservoir.Api.Endpoints;

/// <summary>
/// The job page's Publish tab (doc 07 §2): Recruiters and Admins (doc 06 §4). Text and card are made by the Worker;
/// publishing needs the job's exact Job ID in the text, checked here and again by the Worker.
/// </summary>
public static class JobPostEndpoints
{
    public static IEndpointRouteBuilder MapJobPostEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/jobs/{jobId:guid}/posts").WithTags("Job posts").RequireAuthorization(Policies.RecruiterOrAdmin)
            .WithMetadata(new BodySizeLimit(32 * 1024));
        g.MapGet("/", ListAsync).Produces<JobPostsView>().WithName("ListJobPosts");
        g.MapPost("/", CreateAsync).Validate<CreatePostRequest>().Produces<JobPostView>(StatusCodes.Status201Created).WithName("CreateJobPost");
        g.MapPut("/{postId:guid}", EditAsync).Validate<EditPostRequest>().Produces<JobPostView>().WithName("EditJobPost");
        g.MapPost("/{postId:guid}/regenerate-text", (Guid jobId, Guid postId, JobPostService s, AppDbContext db, CancellationToken ct) =>
            ResultAsync(s.RegenerateAsync(jobId, postId, PostTextMode.Ai, ct), db, ct)).Produces<JobPostView>().WithName("RegenerateJobPostText")
            .WithSummary("Asks the AI to write the text again; the text already there stays until its answer is in.");
        g.MapPost("/{postId:guid}/template-text", (Guid jobId, Guid postId, JobPostService s, AppDbContext db, CancellationToken ct) =>
            ResultAsync(s.RegenerateAsync(jobId, postId, PostTextMode.Template, ct), db, ct)).Produces<JobPostView>().WithName("TemplateJobPostText")
            .WithSummary("Writes the text from the job's details at once, with the apply line.");
        g.MapPost("/{postId:guid}/regenerate-image", (Guid jobId, Guid postId, JobPostService s, AppDbContext db, CancellationToken ct) =>
            ResultAsync(s.RegenerateAsync(jobId, postId, PostTextMode.None, ct), db, ct)).Produces<JobPostView>().WithName("RegenerateJobPostImage");
        g.MapPost("/{postId:guid}/publish", (Guid jobId, Guid postId, JobPostService s, ICurrentRequest current, AppDbContext db, CancellationToken ct) =>
            ResultAsync(s.PublishAsync(jobId, postId, current.UserId!.Value, ct), db, ct)).Produces<JobPostView>().WithName("PublishJobPost");
        g.MapPost("/{postId:guid}/schedule", (Guid jobId, Guid postId, ScheduleRequest req, JobPostService s, ICurrentRequest current, AppDbContext db, CancellationToken ct) =>
            ResultAsync(s.ScheduleAsync(jobId, postId, req.At, current.UserId!.Value, ct), db, ct)).Validate<ScheduleRequest>().Produces<JobPostView>().WithName("ScheduleJobPost");
        g.MapPost("/{postId:guid}/cancel", (Guid jobId, Guid postId, JobPostService s, AppDbContext db, CancellationToken ct) =>
            ResultAsync(s.CancelAsync(jobId, postId, ct), db, ct)).Produces<JobPostView>().WithName("CancelJobPost");
        g.MapPost("/{postId:guid}/mark-posted", (Guid jobId, Guid postId, MarkPostedRequest req, JobPostService s, ICurrentRequest current, AppDbContext db, CancellationToken ct) =>
            ResultAsync(s.MarkPostedAsync(jobId, postId, req.Url, current.UserId!.Value, ct), db, ct)).Validate<MarkPostedRequest>().Produces<JobPostView>().WithName("MarkJobPostPosted");
        g.MapDelete("/{postId:guid}", DeleteAsync).Produces(StatusCodes.Status204NoContent).WithName("DeleteJobPost");
        g.MapGet("/{postId:guid}/image", ImageAsync).Produces(StatusCodes.Status200OK, contentType: "image/png")
            .WithMetadata(new SandboxedFile()).WithName("GetJobPostImage");
        return app;
    }

    private static async Task<IResult> ListAsync(Guid jobId, AppDbContext db, ITenantContext tenant, JobPostService service, TalentReservoirSettings settings, CancellationToken ct)
    {
        var job = await db.Jobs.AsNoTracking().Where(j => j.Id == jobId).Select(j => new { j.Code, j.Status }).SingleOrDefaultAsync(ct);
        if (job is null) return TypedResults.NotFound();
        var accounts = await db.SocialAccounts.AsNoTracking().ToListAsync(ct);
        var posts = await db.JobPosts.AsNoTracking().Where(p => p.JobId == jobId).OrderByDescending(p => p.CreatedAt).ToListAsync(ct);
        var design = OrgSettings.FromJson(await db.Organizations.AsNoTracking().Where(o => o.Id == tenant.OrgId).Select(o => o.SettingsJson).SingleAsync(ct)).SocialCard;
        var channels = Enum.GetValues<SocialChannel>().Select(c =>
        {
            var a = accounts.FirstOrDefault(x => x.Channel == c);
            var (w, h) = design.PixelSize(c); // the size new images are drawn at (ADR 0025)
            return new ChannelStatus(c.ToString().ToLowerInvariant(), service.CapabilityOf(c, a), a?.IsConnected == true ? a.DisplayName : null, a?.PageUrl,
                PostRules.MaxChars(c), w, h);
        }).ToList();
        return TypedResults.Ok(new JobPostsView(job.Code, job.Status == Domain.Jobs.JobStatus.Open, channels, [.. posts.Select(p => View(p, job.Code))], [.. PostRules.Languages]));
    }

    private static async Task<IResult> CreateAsync(Guid jobId, CreatePostRequest req, JobPostService service, ICurrentRequest current, AppDbContext db, CancellationToken ct)
    {
        var mode = req.Text switch { "ai" => PostTextMode.Ai, "none" => PostTextMode.None, _ => PostTextMode.Template };
        var result = await service.CreateAsync(jobId, SocialEndpoints.Channel(req.Channel)!.Value, req.Language, current.UserId!.Value, ct, mode, req.Image);
        if (result.Outcome != PostOutcome.Ok) return await ResultAsync(Task.FromResult(result), db, ct);
        var code = await db.Jobs.AsNoTracking().Where(j => j.Id == jobId).Select(j => j.Code).SingleAsync(ct);
        return TypedResults.Created($"/api/jobs/{jobId}/posts/{result.Post!.Id}", View(result.Post, code));
    }

    private static Task<IResult> EditAsync(Guid jobId, Guid postId, EditPostRequest req, JobPostService service, AppDbContext db, CancellationToken ct) =>
        ResultAsync(service.EditAsync(jobId, postId, req.Content, ct), db, ct);

    private static async Task<IResult> DeleteAsync(Guid jobId, Guid postId, JobPostService service, AppDbContext db, CancellationToken ct)
    {
        var result = await service.DeleteAsync(jobId, postId, ct);
        return result.Outcome == PostOutcome.Ok ? TypedResults.NoContent() : await ResultAsync(Task.FromResult(result), db, ct);
    }

    /// <summary>The card (a PNG the extractor drew). Served sandboxed; ?download=1 saves it for posting by hand.</summary>
    private static async Task<IResult> ImageAsync(Guid jobId, Guid postId, bool? download, AppDbContext db, IObjectStore store, HttpContext http, CancellationToken ct)
    {
        var post = await db.JobPosts.AsNoTracking().Where(p => p.Id == postId && p.JobId == jobId)
            .Select(p => new { p.ImageKey, p.ImageStatus, p.Channel }).SingleOrDefaultAsync(ct);
        if (post is not { ImageStatus: PostWorkStatus.Ready, ImageKey: { } key }) return TypedResults.NotFound();
        var code = await db.Jobs.AsNoTracking().Where(j => j.Id == jobId).Select(j => j.Code).SingleAsync(ct);
        var image = await store.OpenAsync(Application.Abstractions.Buckets.Media, key, ct);
        if (image is null) return TypedResults.NotFound();
        http.Response.RegisterForDisposeAsync(image);
        var name = $"{code}-{post.Channel.ToString().ToLowerInvariant()}.png"; // the Job ID is [A-Z0-9-] only
        http.Response.Headers.ContentDisposition = $"{(download == true ? "attachment" : "inline")}; filename=\"{name}\"";
        return TypedResults.Stream(image.Content, "image/png");
    }

    private static async Task<IResult> ResultAsync(Task<PostResult> task, AppDbContext db, CancellationToken ct)
    {
        var r = await task;
        if (r.Outcome == PostOutcome.Ok)
        {
            var code = await db.Jobs.AsNoTracking().Where(j => j.Id == r.Post!.JobId).Select(j => j.Code).SingleAsync(ct);
            return TypedResults.Ok(View(r.Post!, code));
        }
        return r.Outcome switch
        {
            PostOutcome.NotFound => TypedResults.NotFound(),
            PostOutcome.NotPublishable => Problem(StatusCodes.Status422UnprocessableEntity, "not_publishable", r.Message!),
            PostOutcome.InvalidTime => Invalid("at", r.Message!),
            PostOutcome.InvalidUrl => Invalid("url", r.Message!),
            PostOutcome.JobNotOpen => Problem(StatusCodes.Status409Conflict, "job_not_open", r.Message!),
            PostOutcome.Busy => Problem(StatusCodes.Status409Conflict, "busy", r.Message!),
            PostOutcome.Manual => Problem(StatusCodes.Status409Conflict, "manual_only", r.Message!),
            _ => Problem(StatusCodes.Status409Conflict, "not_editable", r.Message ?? "The post cannot be changed now."),
        };
    }

    internal static JobPostView View(JobPost p, string jobCode) => new(
        p.Id, p.Channel.ToString().ToLowerInvariant(), p.Kind, p.Language, p.Status, p.Content, p.TextStatus, p.ImageStatus,
        p.ImageStatus == PostWorkStatus.Ready && p.ImageKey is not null ? $"/api/jobs/{p.JobId}/posts/{p.Id}/image" : null,
        p.TextModel, p.TextPromptVersion, p.TextError, p.ScheduledAt, p.PublishedAt, p.ExternalUrl, p.Error,
        PostRules.CheckPublishable(p.Content, jobCode, p.Channel), p.Content.Length, p.CreatedAt);

    // ---- contracts -------------------------------------------------------------------------------

    public sealed record JobPostsView(string JobCode, bool JobOpen, List<ChannelStatus> Channels, List<JobPostView> Posts, List<string> Languages);
    public sealed record ChannelStatus(string Channel, SocialCapability Capability, string? PageName, string? PageUrl, int MaxChars, int CardWidth, int CardHeight);

    /// <param name="Problem">Why the text cannot be published as it is (e.g. the Job ID is missing), or null.</param>
    /// <param name="TextModel">Who wrote the text: the AI model, "template", or null after a person edited it (rule 5).</param>
    public sealed record JobPostView(Guid Id, string Channel, JobPostKind Kind, string Language, JobPostStatus Status, string Content,
        PostWorkStatus TextStatus, PostWorkStatus ImageStatus, string? ImageUrl, string? TextModel, string? TextPromptVersion, string? TextError,
        DateTimeOffset? ScheduledAt, DateTimeOffset? PublishedAt, string? ExternalUrl, string? Error, string? Problem, int Length, DateTimeOffset CreatedAt);

    /// <param name="Text">"template" (default: from the job's details, at once), "ai" (written by the AI) or "none".</param>
    /// <param name="Image">Whether to draw the post image now.</param>
    public sealed record CreatePostRequest(string Channel, string Language, string? Text = null, bool Image = true);
    public sealed record EditPostRequest(string Content);
    public sealed record ScheduleRequest(DateTimeOffset At);
    public sealed record MarkPostedRequest(string Url);

    public sealed class CreatePostValidator : AbstractValidator<CreatePostRequest>
    {
        public CreatePostValidator()
        {
            RuleFor(x => x.Channel).Must(c => SocialEndpoints.Channel(c) is not null).WithMessage("Choose Facebook or LinkedIn.");
            RuleFor(x => x.Language).Must(PostRules.IsLanguage).WithMessage("Choose English, Arabic or Kurdish.");
            RuleFor(x => x.Text).Must(t => t is null or "template" or "ai" or "none").WithMessage("Choose template, ai or none.");
            RuleFor(x => x).Must(x => x.Image || x.Text != "none").OverridePropertyName("text").WithMessage("Ask for the text, the image or both.");
        }
    }

    public sealed class EditPostValidator : AbstractValidator<EditPostRequest>
    {
        public EditPostValidator() => RuleFor(x => x.Content).NotNull().MaximumLength(PostRules.LongestPost); // each channel's own limit is checked on publish
    }

    public sealed class ScheduleValidator : AbstractValidator<ScheduleRequest>;

    public sealed class MarkPostedValidator : AbstractValidator<MarkPostedRequest>
    {
        public MarkPostedValidator() => RuleFor(x => x.Url).NotEmpty().MaximumLength(SocialAccount.MaxUrlLength);
    }
}
