using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Application.Llm;
using TalentReservoir.Domain.Ai;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Media;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Security;
using TalentReservoir.Domain.Social;
using TalentReservoir.Infrastructure.Configuration;
using TalentReservoir.Infrastructure.Llm;
using TalentReservoir.Infrastructure.Messaging;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Pipeline;
using TalentReservoir.Infrastructure.Security;

namespace TalentReservoir.Infrastructure.Social;

public static class SocialLinks
{
    /// <summary>Where Facebook or LinkedIn sends the Admin's browser back to: an app page that hands the code to the API (ADR 0017).</summary>
    public static Uri RedirectUri(TalentReservoirSettings settings, SocialChannel channel) =>
        new(settings.PublicUrl, $"admin/social/callback/{channel.ToString().ToLowerInvariant()}");

    public static Uri AdminPage(TalentReservoirSettings settings) => new(settings.PublicUrl, "admin/social");

    /// <summary>The Page choices kept while an Admin picks one: ids and names only.</summary>
    public sealed record PageChoice(string Id, string Name);
}

/// <summary>Shared by the stages: the account of a channel, the Admins to alert, and failure bookkeeping.</summary>
public sealed class SocialAccounts(AppDbContext db, ITenantContext tenant, EmailOutbox outbox, AuditLog audit, TalentReservoirSettings settings, IClock clock)
{
    public Task<SocialAccount?> ForChannelAsync(SocialChannel channel, CancellationToken ct) =>
        db.SocialAccounts.SingleOrDefaultAsync(a => a.Channel == channel, ct);

    /// <summary>Can the Worker publish to this channel right now?</summary>
    public bool CanPublish(SocialAccount? a) =>
        a is { IsConnected: true, Capability: SocialCapability.Api } && (a.Channel != SocialChannel.LinkedIn || settings.Social.LinkedInApiEnabled);

    /// <summary>The connection was refused: posts go by hand until an Admin reconnects; Admins are told once.</summary>
    public async Task MarkBrokenAsync(SocialAccount a, string reason, CancellationToken ct)
    {
        var wasWorking = a.Capability == SocialCapability.Api;
        a.Capability = SocialCapability.ManualOnly;
        a.LastError = SocialAccount.Truncate(reason, SocialAccount.MaxErrorLength);
        a.LastCheckAt = clock.UtcNow;
        audit.Record(AuditActions.SocialCheckFailed, "social_account", a.Id.ToString(), new { channel = a.Channel.ToString() }, userId: null);
        if (wasWorking)
        {
            var orgId = tenant.OrgId;
            var org = await db.Organizations.AsNoTracking().Where(o => o.Id == orgId).Select(o => new { o.Name, o.SettingsJson }).SingleAsync(ct);
            var name = OrgSettings.FromJson(org.SettingsJson).Branding.DisplayName is { Length: > 0 } dn ? dn : org.Name;
            var admins = await (from ur in db.UserRoles
                                join r in db.Roles on ur.RoleId equals r.Id
                                join u in db.Users on ur.UserId equals u.Id
                                where u.OrgId == orgId && u.IsActive && r.Name == Roles.Admin && u.Email != null
                                select u.Email!).ToListAsync(ct);
            foreach (var email in admins.Where(EmailAddressRules.IsValid))
                outbox.Enqueue(orgId, email, EmailTemplates.SocialDisconnected(name, a.Channel.ToString(), SocialLinks.AdminPage(settings).ToString()));
        }
    }
}

/// <summary>
/// Exchanges the authorization code for tokens (ADR 0017). Facebook: code → user token → long-lived user token →
/// the Page's token (the Admin picks a Page when they manage several). LinkedIn: code → access and refresh tokens.
/// The code is single use, so a refused exchange ends the attempt; only network trouble is retried.
/// </summary>
public sealed class SocialConnectStage(
    AppDbContext db, SocialSecrets secrets, FacebookClient facebook, LinkedInClient linkedIn, TalentReservoirSettings settings, AuditLog audit, IClock clock)
    : IPipelineStage
{
    public string Kind => PipelineKinds.SocialConnect;

    public async Task<StageOutcome> RunAsync(Guid entityId, short priority, CancellationToken ct)
    {
        var a = await db.SocialAccounts.SingleOrDefaultAsync(x => x.Id == entityId, ct);
        if (a is null || a.ConnectState != SocialConnectState.Exchanging) return StageOutcome.Done;
        try
        {
            var appSecret = secrets.Unprotect(a, SocialSecrets.Fields.AppSecret, a.AppSecretEncrypted);
            var pending = secrets.UnprotectPending(a);
            var redirect = SocialLinks.RedirectUri(settings, a.Channel);
            if (a.Channel == SocialChannel.Facebook)
            {
                var userToken = pending.UserToken;
                if (userToken is null)
                {
                    if (pending.Code is null || pending.Verifier is null) throw new SocialApiException("The connection attempt is incomplete. Connect again.", SocialFailure.Auth);
                    var shortLived = await facebook.ExchangeCodeAsync(a.AppId!, appSecret, redirect, pending.Code, pending.Verifier, ct);
                    userToken = (await facebook.LongLivedAsync(a.AppId!, appSecret, shortLived.AccessToken, ct)).AccessToken;
                    // The code is single-use: keep what it bought before the next call can fail and be retried (review P10 L4).
                    a.PendingEncrypted = secrets.ProtectPending(a, new SocialPending { UserToken = userToken });
                    await db.SaveChangesAsync(ct);
                }
                var pages = await facebook.PagesAsync(userToken, appSecret, ct);
                FacebookPage? page;
                if (a.ExternalId is { } chosen) page = pages.FirstOrDefault(p => p.Id == chosen);
                else if (pages.Count == 1) page = pages[0];
                else if (pages.Count == 0) throw new SocialApiException("The account that signed in manages no Facebook Page, or did not allow access to one.", SocialFailure.Rejected);
                else
                {
                    // Several Pages: keep the user token (encrypted) and let an Admin pick one.
                    a.PendingEncrypted = secrets.ProtectPending(a, new SocialPending { UserToken = userToken });
                    a.PageChoicesJson = JsonSerializer.Serialize(pages.Take(50).Select(p => new SocialLinks.PageChoice(p.Id, SocialAccount.Truncate(p.Name, SocialAccount.MaxNameLength))));
                    a.ConnectState = SocialConnectState.ChoosingPage;
                    await db.SaveChangesAsync(ct);
                    return StageOutcome.Done;
                }
                if (page is null) throw new SocialApiException("The chosen Page is no longer available to this account.", SocialFailure.Rejected);
                if (page.AccessToken is null) throw new SocialApiException("Facebook gave no Page access; allow the app to manage the Page's posts.", SocialFailure.Rejected);
                a.ExternalId = page.Id;
                a.DisplayName = SocialAccount.Truncate(page.Name, SocialAccount.MaxNameLength);
                if (a.PageUrl is null && PostRules.IsChannelUrl(SocialChannel.Facebook, page.Link)) a.PageUrl = page.Link;
                a.TokenEncrypted = secrets.Protect(a, SocialSecrets.Fields.Token, page.AccessToken);
                a.TokenExpiresAt = null; // Page tokens from a long-lived user token do not expire
            }
            else
            {
                if (!settings.Social.LinkedInApiEnabled) throw new SocialApiException("LinkedIn API publishing is turned off on this server.", SocialFailure.Rejected);
                if (!pending.Exchanged)
                {
                    if (pending.Code is null) throw new SocialApiException("The connection attempt is incomplete. Connect again.", SocialFailure.Auth);
                    Store(a, await linkedIn.ExchangeCodeAsync(a.AppId!, appSecret, redirect, pending.Code, ct));
                    a.PendingEncrypted = secrets.ProtectPending(a, new SocialPending { Exchanged = true }); // single-use code (review P10 L4)
                    await db.SaveChangesAsync(ct);
                }
                var accessToken = secrets.Unprotect(a, SocialSecrets.Fields.Token, a.TokenEncrypted!);
                await linkedIn.CheckAsync(a.ExternalId!, accessToken, ct); // the token can act for this organization
            }
            a.ClearFlow();
            a.ConnectState = SocialConnectState.Connected;
            a.Capability = SocialCapability.Api;
            a.LastError = null;
            a.LastCheckAt = clock.UtcNow;
            audit.Record(AuditActions.SocialConnected, "social_account", a.Id.ToString(), new { channel = a.Channel.ToString(), page = a.ExternalId });
            await db.SaveChangesAsync(ct);
        }
        catch (SocialApiException e) when (e.Failure != SocialFailure.Transient)
        {
            await FailAsync(a, e.Message, ct);
        }
        return StageOutcome.Done;
    }

    internal void Store(SocialAccount a, SocialToken token)
    {
        a.TokenEncrypted = secrets.Protect(a, SocialSecrets.Fields.Token, token.AccessToken);
        a.TokenExpiresAt = token.ExpiresAt;
        if (token.RefreshToken is not null)
        {
            a.RefreshTokenEncrypted = secrets.Protect(a, SocialSecrets.Fields.RefreshToken, token.RefreshToken);
            a.RefreshTokenExpiresAt = token.RefreshExpiresAt;
        }
    }

    private async Task FailAsync(SocialAccount a, string reason, CancellationToken ct)
    {
        a.ClearFlow();
        a.ConnectState = SocialConnectState.Failed;
        a.LastError = SocialAccount.Truncate(reason, SocialAccount.MaxErrorLength);
        audit.Record(AuditActions.SocialConnectFailed, "social_account", a.Id.ToString(), new { channel = a.Channel.ToString() });
        await db.SaveChangesAsync(ct);
    }

    public async Task GiveUpAsync(Guid entityId, string reason, CancellationToken ct)
    {
        var a = await db.SocialAccounts.SingleOrDefaultAsync(x => x.Id == entityId, ct);
        if (a is { ConnectState: SocialConnectState.Exchanging }) await FailAsync(a, reason, ct);
    }
}

/// <summary>Daily: the token still works (doc 07 §3). LinkedIn tokens are refreshed a week before they expire.</summary>
public sealed class SocialCheckStage(
    AppDbContext db, SocialSecrets secrets, FacebookClient facebook, LinkedInClient linkedIn, SocialAccounts accounts, TalentReservoirSettings settings, IClock clock)
    : IPipelineStage
{
    public static readonly TimeSpan RefreshBefore = TimeSpan.FromDays(7);
    public string Kind => PipelineKinds.SocialCheck;

    public async Task<StageOutcome> RunAsync(Guid entityId, short priority, CancellationToken ct)
    {
        var a = await db.SocialAccounts.SingleOrDefaultAsync(x => x.Id == entityId, ct);
        if (a is null || !a.IsConnected) return StageOutcome.Done;
        if (a.Channel == SocialChannel.LinkedIn && !settings.Social.LinkedInApiEnabled) return StageOutcome.Done;
        try
        {
            var appSecret = secrets.Unprotect(a, SocialSecrets.Fields.AppSecret, a.AppSecretEncrypted);
            if (a.Channel == SocialChannel.Facebook)
            {
                var (id, name) = await facebook.CheckAsync(secrets.Unprotect(a, SocialSecrets.Fields.Token, a.TokenEncrypted), appSecret, ct);
                if (id != a.ExternalId) throw new SocialApiException("The token now belongs to a different Page. Connect again.", SocialFailure.Auth);
                if (name.Length > 0) a.DisplayName = SocialAccount.Truncate(name, SocialAccount.MaxNameLength);
            }
            else
            {
                var token = await LinkedInTokenAsync(a, appSecret, ct);
                await linkedIn.CheckAsync(a.ExternalId!, token, ct);
            }
            a.Capability = SocialCapability.Api;
            a.LastError = null;
            a.LastCheckAt = clock.UtcNow;
        }
        catch (SocialApiException e) when (e.Failure == SocialFailure.Auth)
        {
            await accounts.MarkBrokenAsync(a, e.Message, ct);
        }
        catch (SocialApiException e)
        {
            a.LastError = SocialAccount.Truncate(e.Message, SocialAccount.MaxErrorLength); // try again tomorrow; capability unchanged
            a.LastCheckAt = clock.UtcNow;
        }
        await db.SaveChangesAsync(ct);
        return StageOutcome.Done;
    }

    /// <summary>The access token, refreshed first when it expires within a week and a refresh token is still valid.</summary>
    internal async Task<string> LinkedInTokenAsync(SocialAccount a, string appSecret, CancellationToken ct)
    {
        var now = clock.UtcNow;
        if (a.TokenExpiresAt is { } exp && exp - now < RefreshBefore && a.RefreshTokenEncrypted is { Length: > 0 }
            && (a.RefreshTokenExpiresAt is null || a.RefreshTokenExpiresAt > now))
        {
            var refreshed = await linkedIn.RefreshAsync(a.AppId!, appSecret, secrets.Unprotect(a, SocialSecrets.Fields.RefreshToken, a.RefreshTokenEncrypted), ct);
            a.TokenEncrypted = secrets.Protect(a, SocialSecrets.Fields.Token, refreshed.AccessToken);
            a.TokenExpiresAt = refreshed.ExpiresAt;
            if (refreshed.RefreshToken is not null)
            {
                a.RefreshTokenEncrypted = secrets.Protect(a, SocialSecrets.Fields.RefreshToken, refreshed.RefreshToken);
                a.RefreshTokenExpiresAt = refreshed.RefreshExpiresAt;
            }
            await db.SaveChangesAsync(ct);
            return refreshed.AccessToken;
        }
        if (a.TokenExpiresAt is { } e2 && e2 <= now) throw new SocialApiException("The LinkedIn connection expired. Connect again.", SocialFailure.Auth);
        return secrets.Unprotect(a, SocialSecrets.Fields.Token, a.TokenEncrypted);
    }

    public Task GiveUpAsync(Guid entityId, string reason, CancellationToken ct) => Task.CompletedTask;
}

/// <summary>
/// Writes a post's text (doc 07 §2). The AI gets the job's fields, redacted under the provider's data policy, and
/// never the careers email: it writes {{APPLY}} where the apply line goes, and the server puts the line (with the
/// Job ID) there. Without a routed provider, or when the answer is unusable, a fixed template is used.
/// </summary>
public sealed class PostWriteStage(AppDbContext db, ITenantContext tenant, ILlmProviderRouter router, LlmGateway gateway) : IPipelineStage
{
    public const string PromptVersion = "post_writing.v3";
    public const string TemplateVersion = "template.v2";
    public const string Schema = "post_text.v1";
    public const string TemplateModel = "template";
    public string Kind => PipelineKinds.PostWrite;

    /// <summary>
    /// "Write with AI" (the template is written by the API at once, <see cref="Template"/>). Any failure is shown on the
    /// post at once and the text already there is kept: a person is waiting, so there is no silent retrying.
    /// </summary>
    public async Task<StageOutcome> RunAsync(Guid entityId, short priority, CancellationToken ct)
    {
        var post = await db.JobPosts.AsNoTracking().SingleOrDefaultAsync(p => p.Id == entityId, ct);
        if (post is null || post.TextStatus != PostWorkStatus.Pending || !post.Editable) return StageOutcome.Done;
        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == post.JobId, ct);
        var org = await db.Organizations.AsNoTracking().Where(o => o.Id == tenant.OrgId).Select(o => new { o.Name, o.SettingsJson }).SingleAsync(ct);
        var settings = OrgSettings.FromJson(org.SettingsJson);
        var orgName = settings.Branding.DisplayName is { Length: > 0 } dn ? dn : org.Name;

        if (post.Kind == JobPostKind.Filled)
            return await WriteAsync(entityId, PostRules.FilledText(post.Language, job.Title, job.Code), TemplateModel, TemplateVersion, ct);
        if (await router.ProviderForAsync(LlmPurpose.PostWriting, ct) is not { } provider)
            return await FailAsync(entityId, "No AI provider is set up for writing posts (Administration → AI). Write the text from the job details instead.", ct);

        var apply = PostRules.ApplyLine(post.Language, settings.CareersEmail, job.Code, job.Title);
        var (request, hash) = Request(post, job, orgName, settings, provider.DataPolicy);
        try
        {
            var answer = await gateway.CompleteAsync(provider, request, backlog: false, hash, ct);
            var raw = answer.Value["text"]?.GetValue<string>() ?? "";
            var written = PostRules.InsertApplyLine(raw, apply); // the apply line (careers email, subject with the Job ID) is always ours
            // Only the apply line may hold an address, link or phone number (review L7); the length must fit the channel.
            if (HasContact(raw, job.Code, settings.DefaultPhoneRegion))
                return await FailAsync(entityId, "The AI's text held an address, link or phone number, so it was not used. Try again, or write the text from the job details.", ct);
            if (PostRules.CheckPublishable(written, job.Code, post.Channel) is { } problem)
                return await FailAsync(entityId, $"The AI's text could not be used: {problem} Try again, or write the text from the job details.", ct);
            return await WriteAsync(entityId, written, answer.Model, PromptVersion, ct);
        }
        catch (LlmBudgetExceededException)
        {
            return await FailAsync(entityId, "The monthly AI budget is spent. An administrator can raise it (Administration → AI).", ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Busy or unreachable provider, a rejected answer…: tell the person now rather than retry for minutes.
            return await FailAsync(entityId, "The AI could not write the post just now. Try again in a minute, or write the text from the job details.", ct);
        }
    }

    /// <summary>The whole job as a post, from the job's own fields only, ending with the apply line.</summary>
    public static string Template(JobPost post, Job job, OrgSettings settings, string orgName)
    {
        var name = settings.Branding.DisplayName is { Length: > 0 } dn ? dn : orgName;
        var apply = PostRules.ApplyLine(post.Language, settings.CareersEmail, job.Code, job.Title);
        return PostRules.TemplateText(post.Language, name, Facts(job, settings), apply, PostRules.MaxChars(post.Channel));
    }

    // Only if nobody edited the text or asked again meanwhile.
    private async Task<StageOutcome> WriteAsync(Guid id, string text, string model, string version, CancellationToken ct)
    {
        await db.JobPosts.Where(p => p.Id == id && p.TextStatus == PostWorkStatus.Pending && (p.Status == JobPostStatus.Draft || p.Status == JobPostStatus.Failed))
            .ExecuteUpdateAsync(u => u
                .SetProperty(p => p.Content, text)
                .SetProperty(p => p.TextStatus, PostWorkStatus.Ready)
                .SetProperty(p => p.TextError, (string?)null)
                .SetProperty(p => p.TextModel, model)
                .SetProperty(p => p.TextPromptVersion, version), ct);
        return StageOutcome.Done;
    }

    private async Task<StageOutcome> FailAsync(Guid id, string error, CancellationToken ct)
    {
        await db.JobPosts.Where(p => p.Id == id && p.TextStatus == PostWorkStatus.Pending)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.TextStatus, PostWorkStatus.Failed).SetProperty(p => p.TextError, error), ct);
        return StageOutcome.Done;
    }

    /// <summary>Whether the AI's text holds an address, link or phone number; the Job ID (which looks like a number) is set aside first.</summary>
    public static bool HasContact(string text, string jobCode, string? region)
    {
        var probe = text.Replace(jobCode, " ", StringComparison.OrdinalIgnoreCase);
        return LlmInputBuilder.Redact(probe, region) != probe;
    }

    /// <summary>The job's facts for a post; the closing date is the day in the organization's time zone.</summary>
    public static PostJobFacts Facts(Job job, OrgSettings settings) => new(job.Title, job.Location, job.Department, job.EmploymentType, job.Seniority,
        job.ClosesAt is { } c ? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(c, TimeZoneInfo.FindSystemTimeZoneById(settings.DefaultTimeZone)).DateTime) : null,
        job.DescriptionMd, job.RequirementsMd);

    public static (LlmJsonRequest Request, string Hash) Request(JobPost post, Job job, string orgName, OrgSettings settings, LlmDataPolicy policy)
    {
        var template = PromptLibrary.Get(PromptVersion);
        string Clean(string? value, int max) => value is null ? "" : LlmInputBuilder.ForPolicy(value, settings.DefaultPhoneRegion, policy, null, settings.AiStrictRedaction, max);
        var (system, user) = PromptTemplate.Render(template, new Dictionary<string, string>
        {
            ["ORG_DISPLAY_NAME"] = Clean(orgName, 120),
            ["JOB_TITLE"] = Clean(job.Title, 200),
            ["LOCATION"] = Clean(job.Location, 200),
            ["DEPARTMENT"] = Clean(job.Department, 200),
            ["EMPLOYMENT_TYPE"] = job.EmploymentType?.ToString() ?? "",
            ["SENIORITY"] = job.Seniority?.ToString() ?? "",
            ["CLOSES_ON"] = Facts(job, settings).ClosesOn?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) ?? "",
            // Long jobs are cut at a line end and marked "…" (review L6), not mid-word.
            ["DESCRIPTION_MD"] = Clean(PostRules.Shorten(job.DescriptionMd ?? "", 3800), 4000),
            ["REQUIREMENTS_MD"] = Clean(PostRules.Shorten(job.RequirementsMd ?? "", 2800), 3000),
        });
        // The instructions' own values are ours (channel, Job ID, limits), not data.
        system = system
            .Replace("{{CHANNEL}}", post.Channel.ToString(), StringComparison.Ordinal)
            .Replace("{{JOB_CODE}}", job.Code, StringComparison.Ordinal)
            .Replace("{{MAX_CHARS}}", PostRules.TargetChars(post.Channel).ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{{LANGUAGE}}", PostRules.LanguageName(post.Language), StringComparison.Ordinal);
        return (new LlmJsonRequest(LlmPurpose.PostWriting, Schema, PromptVersion, system, user), PromptTemplate.Hash(template));
    }

    public Task GiveUpAsync(Guid entityId, string reason, CancellationToken ct) =>
        db.JobPosts.Where(p => p.Id == entityId && p.TextStatus == PostWorkStatus.Pending)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.TextStatus, PostWorkStatus.Failed), ct);
}

/// <summary>Has the extractor draw the post's card (ADR 0017) and stores it in the media bucket, content-addressed.</summary>
public sealed class PostRenderStage(AppDbContext db, ITenantContext tenant, JobCardRenderer renderer, IObjectStore store) : IPipelineStage
{
    public const long MaxLogoBytes = 4 * 1024 * 1024;
    public string Kind => PipelineKinds.PostRender;

    public static string ImageKeyFor(Guid orgId, byte[] sha256) => $"{orgId:N}/posts/{Convert.ToHexStringLower(sha256)}.png";

    public async Task<StageOutcome> RunAsync(Guid entityId, short priority, CancellationToken ct)
    {
        var post = await db.JobPosts.AsNoTracking().SingleOrDefaultAsync(p => p.Id == entityId, ct);
        if (post is null || post.ImageStatus != PostWorkStatus.Pending || !post.Editable) return StageOutcome.Done;
        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == post.JobId, ct);
        var org = await db.Organizations.AsNoTracking().Where(o => o.Id == tenant.OrgId).Select(o => new { o.Name, o.SettingsJson }).SingleAsync(ct);
        var settings = OrgSettings.FromJson(org.SettingsJson);
        var design = settings.SocialCard;
        var (primary, _) = JobCardRequests.Colours(design, settings.Branding);

        // The logo made for the surface it sits on, or the other one if only one was uploaded.
        string? logo = null;
        if (design.ShowLogo)
        {
            var logos = await db.MediaAssets.AsNoTracking()
                .Where(m => (m.Purpose == MediaPurpose.LogoLight || m.Purpose == MediaPurpose.LogoDark) && m.CompanyId == null && m.Active && m.Status == MediaStatus.Ready)
                .Select(m => new { m.Purpose, m.ResultKey }).ToListAsync(ct);
            var logoKey = JobCardRequests.LogoPreference(design, primary)
                .Select(p => logos.FirstOrDefault(l => l.Purpose == p)?.ResultKey).FirstOrDefault(k => k is not null);
            if (logoKey is not null) logo = Convert.ToBase64String(await store.ReadAllAsync(Buckets.Media, logoKey, MaxLogoBytes, ct));
        }
        var request = JobCardRequests.Build(design, settings, org.Name, new CardJob(job.Title, job.Code, job.Location, job.EmploymentType),
            post.Language, post.Channel, logo);
        try
        {
            var png = await renderer.RenderAsync(request, ct);
            var key = ImageKeyFor(tenant.OrgId, SHA256.HashData(png));
            if (!await store.ExistsAsync(Buckets.Media, key, ct))
                await store.PutAsync(Buckets.Media, key, new MemoryStream(png), "image/png", ct);
            await Finish(entityId, PostWorkStatus.Ready, key, ct);
        }
        catch (ImageRejectedException)
        {
            await Finish(entityId, PostWorkStatus.Failed, null, ct);
        }
        return StageOutcome.Done;
    }

    private Task<int> Finish(Guid id, PostWorkStatus status, string? key, CancellationToken ct) =>
        db.JobPosts.Where(p => p.Id == id && p.ImageStatus == PostWorkStatus.Pending)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.ImageStatus, status).SetProperty(p => p.ImageKey, key), ct);

    internal static bool IsDark(string hex)
    {
        if (hex.Length != 7 || hex[0] != '#') return true;
        static double Ch(string h, int i)
        {
            var v = Convert.ToInt32(h.Substring(i, 2), 16) / 255.0;
            return v <= 0.03928 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
        }
        var l = 0.2126 * Ch(hex, 1) + 0.7152 * Ch(hex, 3) + 0.0722 * Ch(hex, 5);
        const double inkLuminance = 0.0089; // the card's dark text colour, #111827
        return 1.05 / (l + 0.05) >= (l + 0.05) / (inkLuminance + 0.05); // white text reads better: a dark card (same rule as the extractor)
    }

    public Task GiveUpAsync(Guid entityId, string reason, CancellationToken ct) => Finish(entityId, PostWorkStatus.Failed, null, ct);
}

/// <summary>
/// Publishes a post (doc 07 §3–4). Publishing is not idempotent, so once the request may have left, the post is
/// never sent again automatically: any failure from then on marks it Failed and a person decides (rule 10 by
/// design, ADR 0017). The Job ID rule is checked again here, whatever the API checked.
/// </summary>
public sealed class PostPublishStage(
    AppDbContext db, SocialAccounts accounts, SocialSecrets secrets, FacebookClient facebook, LinkedInClient linkedIn, SocialCheckStage tokens,
    IObjectStore store, AuditLog audit, IClock clock) : IPipelineStage
{
    public const long MaxImageBytes = 4 * 1024 * 1024;
    public const string Interrupted = "Publishing was interrupted; the post may or may not be on the page. Check the page before trying again.";
    public string Kind => PipelineKinds.PostPublish;

    public async Task<StageOutcome> RunAsync(Guid entityId, short priority, CancellationToken ct)
    {
        var post = await db.JobPosts.SingleOrDefaultAsync(p => p.Id == entityId, ct);
        if (post is null || post.Status != JobPostStatus.Publishing) return StageOutcome.Done;
        if (post.SendStartedAt is not null) return await FailAsync(post, Interrupted, ct);

        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == post.JobId, ct);
        if (PostRules.CheckPublishable(post.Content, job.Code, post.Channel) is { } problem) return await FailAsync(post, problem, ct);
        if (post.Kind == JobPostKind.Opening && job.Status != JobStatus.Open)
            return await FailAsync(post, "The job is no longer open, so its opening was not announced.", ct);
        if (post.TextStatus == PostWorkStatus.Pending || post.ImageStatus == PostWorkStatus.Pending)
            return StageOutcome.Later(TimeSpan.FromSeconds(20), "Waiting for the post's text or image.");

        var account = await accounts.ForChannelAsync(post.Channel, ct);
        if (!accounts.CanPublish(account))
        {
            post.Status = JobPostStatus.ManualPending;
            post.Error = $"{post.Channel} is not connected for automatic posting: post it by hand, then mark it as posted.";
            await db.SaveChangesAsync(ct);
            return StageOutcome.Done;
        }

        byte[]? png = null;
        if (post.Kind == JobPostKind.Opening && post.ImageStatus == PostWorkStatus.Ready && post.ImageKey is { } key)
            png = await store.ReadAllAsync(Buckets.Media, key, MaxImageBytes, ct);

        string appSecret, token;
        try
        {
            appSecret = secrets.Unprotect(account!, SocialSecrets.Fields.AppSecret, account!.AppSecretEncrypted);
            token = account.Channel == SocialChannel.LinkedIn
                ? await tokens.LinkedInTokenAsync(account, appSecret, ct)
                : secrets.Unprotect(account, SocialSecrets.Fields.Token, account.TokenEncrypted);
        }
        catch (SocialApiException e) when (e.Failure == SocialFailure.Auth)
        {
            await accounts.MarkBrokenAsync(account!, e.Message, ct);
            return await FailAsync(post, e.Message, ct);
        }

        post.SendStartedAt = clock.UtcNow;
        await db.SaveChangesAsync(ct);
        try
        {
            var (id, url) = account.Channel == SocialChannel.Facebook
                ? await facebook.PublishAsync(account.ExternalId!, token, appSecret, post.Content, png, ct)
                : await linkedIn.PublishAsync(account.ExternalId!, token, post.Content, png, ct);
            post.Status = JobPostStatus.Published;
            post.PublishedAt = clock.UtcNow;
            post.ExternalId = id;
            post.ExternalUrl = url;
            post.Error = null;
            audit.Record(AuditActions.JobPostPublished, "job_post", post.Id.ToString(), new { job = post.JobId, channel = post.Channel.ToString(), external = id }, userId: post.PublishedBy);
            await db.SaveChangesAsync(CancellationToken.None);
            return StageOutcome.Done;
        }
        catch (SocialApiException e)
        {
            if (e.Failure == SocialFailure.Auth) await accounts.MarkBrokenAsync(account, e.Message, CancellationToken.None);
            return await FailAsync(post, e.Message, CancellationToken.None);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return await FailAsync(post, Interrupted, CancellationToken.None);
        }
    }

    private async Task<StageOutcome> FailAsync(JobPost post, string reason, CancellationToken ct)
    {
        post.Status = JobPostStatus.Failed;
        post.SendStartedAt = null;
        post.Error = SocialAccount.Truncate(reason, JobPost.MaxErrorLength);
        audit.Record(AuditActions.JobPostFailed, "job_post", post.Id.ToString(), new { job = post.JobId, channel = post.Channel.ToString() }, userId: post.PublishedBy);
        await db.SaveChangesAsync(ct);
        return StageOutcome.Done;
    }

    public async Task GiveUpAsync(Guid entityId, string reason, CancellationToken ct)
    {
        var post = await db.JobPosts.SingleOrDefaultAsync(p => p.Id == entityId, ct);
        if (post is { Status: JobPostStatus.Publishing }) await FailAsync(post, post.SendStartedAt is null ? reason : Interrupted, ct);
    }
}
