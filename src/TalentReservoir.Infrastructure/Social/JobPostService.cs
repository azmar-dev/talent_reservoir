using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Security;
using TalentReservoir.Domain.Social;
using TalentReservoir.Infrastructure.Configuration;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Pipeline;
using TalentReservoir.Infrastructure.Security;

namespace TalentReservoir.Infrastructure.Social;

public enum PostOutcome { Ok, NotFound, NotEditable, JobNotOpen, NotPublishable, Busy, Manual, InvalidTime, InvalidUrl }

/// <summary>How a post's text is written: from the job's own details at once, by the AI in the Worker, or not yet.</summary>
public enum PostTextMode { None, Template, Ai }

public sealed record PostResult(PostOutcome Outcome, JobPost? Post = null, string? Message = null)
{
    public static PostResult Of(PostOutcome o, string? message = null) => new(o, null, message);
}

/// <summary>
/// Job posts as people use them (doc 07 §2): create (the Worker writes the text and draws the card), edit, publish
/// now or on a schedule, the manual flow, and the optional "position filled" update. The Job ID rule is enforced
/// here before anything is queued, and again by the Worker before sending.
/// </summary>
public sealed class JobPostService(AppDbContext db, ITenantContext tenant, IIdGenerator ids, IClock clock, AuditLog audit,
    PipelineScheduler scheduler, TalentReservoirSettings settings)
{
    public static readonly TimeSpan MaxScheduleAhead = TimeSpan.FromDays(90);
    public static readonly TimeSpan MinScheduleAhead = TimeSpan.FromMinutes(2);

    /// <summary>What a channel can do now, as the composer sees it.</summary>
    public SocialCapability CapabilityOf(SocialChannel channel, SocialAccount? a)
    {
        if (channel == SocialChannel.LinkedIn && !settings.Social.LinkedInApiEnabled) return SocialCapability.ManualOnly;
        if (a is null || !a.IsConnected) return a?.Capability == SocialCapability.ManualOnly ? SocialCapability.ManualOnly : SocialCapability.NotConfigured;
        return a.Capability;
    }

    /// <summary>A new draft post with the parts asked for: its text (from the job's details, or by the AI) and/or its
    /// image. What is left out can be added on the post later.</summary>
    public async Task<PostResult> CreateAsync(Guid jobId, SocialChannel channel, string language, Guid userId, CancellationToken ct,
        PostTextMode text = PostTextMode.Template, bool image = true)
    {
        var job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null) return PostResult.Of(PostOutcome.NotFound);
        if (job.Status is not (JobStatus.Draft or JobStatus.Open)) return PostResult.Of(PostOutcome.JobNotOpen, "Posts can be made for draft and open jobs only.");
        var post = new JobPost
        {
            Id = ids.NewId(), OrgId = tenant.OrgId, JobId = jobId, Channel = channel, Language = language,
            ImageStatus = image ? PostWorkStatus.Pending : PostWorkStatus.None, CreatedBy = userId, CreatedAt = clock.UtcNow,
        };
        await SetTextAsync(post, job, text, ct);
        db.JobPosts.Add(post);
        audit.Record(AuditActions.JobPostCreated, "job_post", post.Id.ToString(), new { job = jobId, channel = channel.ToString(), language, text = text.ToString(), image });
        await db.SaveChangesAsync(ct);
        if (text == PostTextMode.Ai) await scheduler.EnqueueAsync(PipelineKinds.PostWrite, post.Id, PipelinePriority.Live, ct);
        if (image) await scheduler.EnqueueAsync(PipelineKinds.PostRender, post.Id, PipelinePriority.Live, ct);
        return new PostResult(PostOutcome.Ok, post);
    }

    /// <summary>The template is written here and now (no AI, no egress: only the job's own fields); the AI's text comes
    /// from the Worker. Both end with the apply line: the careers email and the subject with the Job ID.</summary>
    private async Task SetTextAsync(JobPost post, Job job, PostTextMode mode, CancellationToken ct)
    {
        post.TextError = null;
        switch (mode)
        {
            case PostTextMode.Template:
                var org = await db.Organizations.AsNoTracking().Where(o => o.Id == tenant.OrgId).Select(o => new { o.Name, o.SettingsJson }).SingleAsync(ct);
                post.Content = PostWriteStage.Template(post, job, OrgSettings.FromJson(org.SettingsJson), org.Name);
                (post.TextStatus, post.TextModel, post.TextPromptVersion) = (PostWorkStatus.Ready, PostWriteStage.TemplateModel, PostWriteStage.TemplateVersion);
                break;
            case PostTextMode.Ai:
                post.TextStatus = PostWorkStatus.Pending; // the text already there stays until the AI's replaces it
                break;
            default:
                post.TextStatus = PostWorkStatus.None;
                break;
        }
    }

    public async Task<PostResult> EditAsync(Guid jobId, Guid postId, string content, CancellationToken ct)
    {
        var post = await FindAsync(jobId, postId, ct);
        if (post is null) return PostResult.Of(PostOutcome.NotFound);
        if (!post.Editable) return PostResult.Of(PostOutcome.NotEditable, "This post can no longer be changed.");
        post.Content = content.Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        post.TextStatus = PostWorkStatus.Ready; // a person's text wins over a write still in flight
        post.TextError = null;
        post.TextModel = null;
        post.TextPromptVersion = null;
        if (!await SaveAsync(ct)) return Changed;
        return new PostResult(PostOutcome.Ok, post);
    }

    /// <summary>Writes the text again (<paramref name="text"/>: from the job's details or by the AI), or draws the image again.</summary>
    public async Task<PostResult> RegenerateAsync(Guid jobId, Guid postId, PostTextMode text, CancellationToken ct)
    {
        var post = await FindAsync(jobId, postId, ct);
        if (post is null) return PostResult.Of(PostOutcome.NotFound);
        if (!post.Editable) return PostResult.Of(PostOutcome.NotEditable, "This post can no longer be changed.");
        if (text == PostTextMode.None)
        {
            if (post.Kind != JobPostKind.Opening) return PostResult.Of(PostOutcome.NotEditable, "A \"position filled\" update has no image.");
            post.ImageStatus = PostWorkStatus.Pending;
        }
        else
        {
            if (post.Kind != JobPostKind.Opening) return PostResult.Of(PostOutcome.NotEditable, "A \"position filled\" update keeps its short text.");
            var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == jobId, ct);
            await SetTextAsync(post, job, text, ct);
        }
        if (!await SaveAsync(ct)) return Changed;
        if (text == PostTextMode.None) await scheduler.EnqueueAsync(PipelineKinds.PostRender, post.Id, PipelinePriority.Live, ct);
        else if (text == PostTextMode.Ai) await scheduler.EnqueueAsync(PipelineKinds.PostWrite, post.Id, PipelinePriority.Live, ct);
        return new PostResult(PostOutcome.Ok, post);
    }

    /// <summary>Publish now: the Worker sends it, or (channel not connected) the manual flow starts.</summary>
    public async Task<PostResult> PublishAsync(Guid jobId, Guid postId, Guid userId, CancellationToken ct)
    {
        var (post, problem) = await ReadyToPublishAsync(jobId, postId, ct);
        if (problem is not null) return problem;
        var account = await db.SocialAccounts.AsNoTracking().SingleOrDefaultAsync(a => a.Channel == post!.Channel, ct);
        post!.PublishedBy = userId;
        post.Error = null;
        post.ScheduledAt = null;
        post.SendStartedAt = null;
        if (CapabilityOf(post.Channel, account) == SocialCapability.Api)
        {
            post.Status = JobPostStatus.Publishing;
            audit.Record(AuditActions.JobPostPublishRequested, "job_post", post.Id.ToString(), new { job = jobId, channel = post.Channel.ToString() });
            if (!await SaveAsync(ct)) return Changed;
            await scheduler.EnqueueAsync(PipelineKinds.PostPublish, post.Id, PipelinePriority.Live, ct);
        }
        else
        {
            post.Status = JobPostStatus.ManualPending;
            audit.Record(AuditActions.JobPostPublishRequested, "job_post", post.Id.ToString(), new { job = jobId, channel = post.Channel.ToString(), manual = true });
            if (!await SaveAsync(ct)) return Changed;
        }
        return new PostResult(PostOutcome.Ok, post);
    }

    public async Task<PostResult> ScheduleAsync(Guid jobId, Guid postId, DateTimeOffset at, Guid userId, CancellationToken ct)
    {
        var now = clock.UtcNow;
        if (at < now + MinScheduleAhead || at > now + MaxScheduleAhead)
            return PostResult.Of(PostOutcome.InvalidTime, "Choose a time at least 2 minutes and at most 90 days from now.");
        var (post, problem) = await ReadyToPublishAsync(jobId, postId, ct);
        if (problem is not null) return problem;
        var account = await db.SocialAccounts.AsNoTracking().SingleOrDefaultAsync(a => a.Channel == post!.Channel, ct);
        if (CapabilityOf(post!.Channel, account) != SocialCapability.Api)
            return PostResult.Of(PostOutcome.Manual, $"{post.Channel} is not connected for automatic posting, so the post cannot be scheduled. Post it by hand instead.");
        post.Status = JobPostStatus.Scheduled;
        post.ScheduledAt = at;
        post.PublishedBy = userId;
        post.Error = null;
        audit.Record(AuditActions.JobPostScheduled, "job_post", post.Id.ToString(), new { job = jobId, channel = post.Channel.ToString(), at });
        if (!await SaveAsync(ct)) return Changed;
        return new PostResult(PostOutcome.Ok, post);
    }

    /// <summary>A scheduled post back to draft; a manual post that will not be made after all, too.</summary>
    public async Task<PostResult> CancelAsync(Guid jobId, Guid postId, CancellationToken ct)
    {
        var post = await FindAsync(jobId, postId, ct);
        if (post is null) return PostResult.Of(PostOutcome.NotFound);
        var moved = await db.JobPosts.Where(p => p.Id == postId && (p.Status == JobPostStatus.Scheduled || p.Status == JobPostStatus.ManualPending))
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.Status, JobPostStatus.Draft).SetProperty(p => p.ScheduledAt, (DateTimeOffset?)null), ct);
        if (moved == 0) return PostResult.Of(PostOutcome.NotEditable, "Only scheduled or manual posts can be cancelled.");
        audit.Record(AuditActions.JobPostCancelled, "job_post", post.Id.ToString(), new { job = jobId, channel = post.Channel.ToString(), from = post.Status.ToString() });
        await db.SaveChangesAsync(ct);
        await db.Entry(post).ReloadAsync(ct);
        return new PostResult(PostOutcome.Ok, post);
    }

    /// <summary>The manual flow's last step: the person posted it themselves and gives its address.</summary>
    public async Task<PostResult> MarkPostedAsync(Guid jobId, Guid postId, string url, Guid userId, CancellationToken ct)
    {
        var post = await FindAsync(jobId, postId, ct);
        if (post is null) return PostResult.Of(PostOutcome.NotFound);
        if (post.Status is not (JobPostStatus.ManualPending or JobPostStatus.Draft or JobPostStatus.Failed))
            return PostResult.Of(PostOutcome.NotEditable, "This post is already published or on its way.");
        if (!PostRules.IsChannelUrl(post.Channel, url))
            return PostResult.Of(PostOutcome.InvalidUrl, $"Paste the post's https address on {(post.Channel == SocialChannel.Facebook ? "facebook.com" : "linkedin.com")}.");
        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == jobId, ct);
        if (PostRules.CheckPublishable(post.Content, job.Code, post.Channel) is { } problem) return PostResult.Of(PostOutcome.NotPublishable, problem);
        post.Status = JobPostStatus.Published;
        post.ExternalUrl = url.Trim();
        post.PublishedAt = clock.UtcNow;
        post.PublishedBy = userId;
        post.Error = null;
        audit.Record(AuditActions.JobPostMarkedPosted, "job_post", post.Id.ToString(), new { job = jobId, channel = post.Channel.ToString() });
        if (!await SaveAsync(ct)) return Changed;
        return new PostResult(PostOutcome.Ok, post);
    }

    public async Task<PostResult> DeleteAsync(Guid jobId, Guid postId, CancellationToken ct)
    {
        var post = await FindAsync(jobId, postId, ct);
        if (post is null) return PostResult.Of(PostOutcome.NotFound);
        if (post.Status is not (JobPostStatus.Draft or JobPostStatus.Failed or JobPostStatus.ManualPending))
            return PostResult.Of(PostOutcome.NotEditable, "Published, scheduled and sending posts are kept.");
        db.JobPosts.Remove(post);
        audit.Record(AuditActions.JobPostDeleted, "job_post", post.Id.ToString(), new { job = jobId, channel = post.Channel.ToString() });
        if (!await SaveAsync(ct)) return Changed;
        return new PostResult(PostOutcome.Ok);
    }

    /// <summary>
    /// When a job closes and the org turned this on: a short "position filled" post on each channel where the opening
    /// was published (doc 07 §2), in the same language. It names the Job ID, so it passes the same rule.
    /// </summary>
    public async Task AnnounceFilledAsync(Job job, CancellationToken ct)
    {
        var org = await db.Organizations.AsNoTracking().Where(o => o.Id == tenant.OrgId).Select(o => o.SettingsJson).SingleAsync(ct);
        if (!OrgSettings.FromJson(org).SocialAnnounceFilled) return;
        var published = await db.JobPosts.AsNoTracking().Where(p => p.JobId == job.Id && p.Status == JobPostStatus.Published)
            .Select(p => new { p.Channel, p.Kind, p.Language, p.PublishedAt }).ToListAsync(ct);
        var now = clock.UtcNow;
        var created = new List<Guid>();
        foreach (var channel in published.Where(p => p.Kind == JobPostKind.Opening).GroupBy(p => p.Channel))
        {
            if (published.Any(p => p.Channel == channel.Key && p.Kind == JobPostKind.Filled)) continue;
            if (await db.JobPosts.AnyAsync(p => p.JobId == job.Id && p.Channel == channel.Key && p.Kind == JobPostKind.Filled, ct)) continue;
            var lang = channel.OrderByDescending(p => p.PublishedAt).First().Language;
            var post = new JobPost
            {
                Id = ids.NewId(), OrgId = tenant.OrgId, JobId = job.Id, Channel = channel.Key, Kind = JobPostKind.Filled, Language = lang,
                Content = PostRules.FilledText(lang, job.Title, job.Code), TextStatus = PostWorkStatus.Ready, TextModel = PostWriteStage.TemplateModel,
                TextPromptVersion = "template.v1", Status = JobPostStatus.Publishing, CreatedAt = now,
            };
            db.JobPosts.Add(post);
            audit.Record(AuditActions.JobPostCreated, "job_post", post.Id.ToString(), new { job = job.Id, channel = channel.Key.ToString(), kind = "Filled" });
            created.Add(post.Id);
        }
        if (created.Count == 0) return;
        await db.SaveChangesAsync(ct);
        // Not connected: the publish stage turns them into manual posts for someone to make by hand.
        foreach (var id in created) await scheduler.EnqueueAsync(PipelineKinds.PostPublish, id, PipelinePriority.Live, ct);
    }

    /// <summary>
    /// A job leaves Open: its scheduled opening posts go back to draft, so an announcement never appears for a closed
    /// job (security review M2). Conditional, so a post the sweep already took is left to the publish stage's own check.
    /// </summary>
    public async Task UnscheduleOpeningsAsync(Guid jobId, CancellationToken ct)
    {
        var ids = await db.JobPosts.Where(p => p.JobId == jobId && p.Kind == JobPostKind.Opening && p.Status == JobPostStatus.Scheduled)
            .Select(p => p.Id).ToListAsync(ct);
        foreach (var id in ids)
        {
            var moved = await db.JobPosts.Where(p => p.Id == id && p.Status == JobPostStatus.Scheduled)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.Status, JobPostStatus.Draft).SetProperty(p => p.ScheduledAt, (DateTimeOffset?)null), ct);
            if (moved == 1) audit.Record(AuditActions.JobPostCancelled, "job_post", id.ToString(), new { job = jobId, from = "Scheduled", reason = "job_not_open" });
        }
    }

    private static readonly PostResult Changed = PostResult.Of(PostOutcome.NotEditable, "Someone else changed this post just now. Reload and try again.");

    /// <summary>Saves, or reports a concurrent change (row version) instead of overwriting it.</summary>
    private async Task<bool> SaveAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            db.ChangeTracker.Clear();
            return false;
        }
    }

    private Task<JobPost?> FindAsync(Guid jobId, Guid postId, CancellationToken ct) =>
        db.JobPosts.SingleOrDefaultAsync(p => p.Id == postId && p.JobId == jobId, ct);

    private async Task<(JobPost? Post, PostResult? Problem)> ReadyToPublishAsync(Guid jobId, Guid postId, CancellationToken ct)
    {
        var post = await FindAsync(jobId, postId, ct);
        if (post is null) return (null, PostResult.Of(PostOutcome.NotFound));
        if (post.Status is not (JobPostStatus.Draft or JobPostStatus.Failed or JobPostStatus.ManualPending))
            return (null, PostResult.Of(PostOutcome.NotEditable, "This post is already published or on its way."));
        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == jobId, ct);
        if (job.Status != JobStatus.Open) return (null, PostResult.Of(PostOutcome.JobNotOpen, "Open the job before publishing it."));
        if (post.TextStatus == PostWorkStatus.Pending || post.ImageStatus == PostWorkStatus.Pending)
            return (null, PostResult.Of(PostOutcome.Busy, "The text or image is still being made. Try again in a moment."));
        if (PostRules.CheckPublishable(post.Content, job.Code, post.Channel) is { } problem)
            return (null, PostResult.Of(PostOutcome.NotPublishable, problem));
        return (post, null);
    }
}
