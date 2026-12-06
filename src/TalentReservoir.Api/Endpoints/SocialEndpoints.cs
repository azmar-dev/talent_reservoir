using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Api.Security;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Security;
using TalentReservoir.Domain.Social;
using TalentReservoir.Infrastructure.Configuration;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Pipeline;
using TalentReservoir.Infrastructure.Security;
using TalentReservoir.Infrastructure.Social;
using static TalentReservoir.Api.Endpoints.EndpointHelpers;

namespace TalentReservoir.Api.Endpoints;

/// <summary>
/// Admin → Social (doc 07, ADR 0017). App credentials are encrypted here and never returned. The API never calls
/// Facebook or LinkedIn: it builds the authorization link, checks the browser's return (state, single use, same
/// Admin, not expired) and hands the code, encrypted, to the Worker, which does the token exchange (ADR 0003).
/// </summary>
public static class SocialEndpoints
{
    public static IEndpointRouteBuilder MapSocialEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin/social").WithTags("Social").RequireAuthorization(Policies.Admin)
            .WithMetadata(new BodySizeLimit(16 * 1024));
        g.MapGet("/", ListAsync).Produces<SocialOverview>().WithName("GetSocial");
        g.MapGet("/card", GetCardAsync).Produces<CardSettings>().WithName("GetSocialCard");
        g.MapPut("/card", SaveCardAsync).Validate<CardDesign>().Produces<CardSettings>().WithName("SaveSocialCard");
        g.MapPost("/card/previews", RequestPreviewAsync).Validate<CardPreviewRequest>().Produces<CardPreviewView>(StatusCodes.Status202Accepted)
            .Produces(StatusCodes.Status429TooManyRequests).WithName("RequestCardPreview");
        g.MapGet("/card/previews/{id:guid}", GetPreviewAsync).Produces<CardPreviewView>().WithName("GetCardPreview");
        g.MapGet("/card/previews/{id:guid}/image", GetPreviewImageAsync).Produces(StatusCodes.Status200OK, contentType: "image/png")
            .WithMetadata(new SandboxedFile()).WithName("GetCardPreviewImage");
        g.MapPut("/options", SaveOptionsAsync).Validate<SocialOptionsRequest>().Produces<SocialOverview>().WithName("SaveSocialOptions");
        g.MapPut("/{channel}", SaveAsync).Validate<SocialSettingsRequest>().Produces<SocialAccountView>().WithName("SaveSocialAccount");
        g.MapPost("/{channel}/connect", ConnectAsync).Produces<ConnectStart>().WithName("ConnectSocialAccount");
        g.MapPost("/{channel}/callback", CallbackAsync).Validate<SocialCallbackRequest>().Produces<SocialAccountView>().WithName("CompleteSocialConnect");
        g.MapPost("/{channel}/page", ChoosePageAsync).Validate<ChoosePageRequest>().Produces<SocialAccountView>().WithName("ChooseSocialPage");
        g.MapPost("/{channel}/check", CheckAsync).Produces<SocialAccountView>(StatusCodes.Status202Accepted).WithName("CheckSocialAccount");
        g.MapPost("/{channel}/disconnect", DisconnectAsync).Produces<SocialAccountView>().WithName("DisconnectSocialAccount");
        return app;
    }

    // ---- handlers --------------------------------------------------------------------------------

    private static async Task<IResult> ListAsync(AppDbContext db, ITenantContext tenant, JobPostService posts, TalentReservoirSettings settings, CancellationToken ct)
    {
        var accounts = await db.SocialAccounts.AsNoTracking().ToListAsync(ct);
        var org = OrgSettings.FromJson(await db.Organizations.AsNoTracking().Where(o => o.Id == tenant.OrgId).Select(o => o.SettingsJson).SingleAsync(ct));
        return TypedResults.Ok(new SocialOverview(
            [.. Enum.GetValues<SocialChannel>().Select(c => View(c, accounts.FirstOrDefault(a => a.Channel == c), posts, settings))],
            org.SocialAnnounceFilled));
    }

    // ---- the job post image (ADR 0025) ----

    private static async Task<IResult> GetCardAsync(AppDbContext db, ITenantContext tenant, CancellationToken ct)
    {
        var org = OrgSettings.FromJson(await db.Organizations.AsNoTracking().Where(o => o.Id == tenant.OrgId).Select(o => o.SettingsJson).SingleAsync(ct));
        return TypedResults.Ok(CardSettings.From(org.SocialCard));
    }

    private static async Task<IResult> SaveCardAsync(CardDesign req, AppDbContext db, ITenantContext tenant, AuditLog audit, CancellationToken ct)
    {
        var org = await db.Organizations.SingleAsync(o => o.Id == tenant.OrgId, ct);
        var current = OrgSettings.FromJson(org.SettingsJson);
        var design = Normalized(req);
        if (design.ToJson() != current.SocialCard.ToJson())
        {
            org.SettingsJson = (current with { SocialCard = design }).ToJson();
            // Before and after: the wording and highlights appear on public posts (review L4). The design holds no personal data.
            audit.Record(AuditActions.SocialSettingsChanged, "organization", org.Id.ToString(), new { cardBefore = current.SocialCard.ToJson(), cardAfter = design.ToJson() });
            await db.SaveChangesAsync(ct);
        }
        return TypedResults.Ok(CardSettings.From(design));
    }

    /// <summary>Trims the texts and leaves out empty ones, so "use the built-in wording" is stored as nothing.</summary>
    private static CardDesign Normalized(CardDesign d) => d with
    {
        Primary = d.UseBrandColors ? null : d.Primary?.ToUpperInvariant(),
        Accent = d.UseBrandColors ? null : d.Accent?.ToUpperInvariant(),
        Words = (d.Words ?? new Dictionary<string, CardWords>())
            .Where(kv => kv.Value is not null)
            .Select(kv => (kv.Key, Words: new CardWords { Headline = Blank(kv.Value.Headline), Tagline = Blank(kv.Value.Tagline), Button = Blank(kv.Value.Button) }))
            .Where(x => x.Words.Headline is not null || x.Words.Tagline is not null || x.Words.Button is not null)
            .ToDictionary(x => x.Key, x => x.Words),
        Highlights = d.Highlights?.Select(h => h with
        {
            Labels = (h.Labels ?? new Dictionary<string, string>()).Where(kv => !string.IsNullOrWhiteSpace(kv.Value)).ToDictionary(kv => kv.Key, kv => kv.Value.Trim()),
        }).ToList(),
    };

    private static async Task<IResult> RequestPreviewAsync(CardPreviewRequest req, AppDbContext db, ITenantContext tenant, ICurrentRequest current,
        IIdGenerator ids, IClock clock, PipelineScheduler scheduler, CancellationToken ct)
    {
        var user = current.UserId ?? throw new InvalidOperationException("No signed-in user.");
        var since = clock.UtcNow.AddHours(-1);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await CardPreviewLock.LockUserAsync(db, user, ct);
        // Counted before older ones are removed: replaced previews still count toward the hour.
        if (await db.CardPreviews.CountAsync(p => p.RequestedBy == user && p.CreatedAt >= since, ct) >= CardPreview.HourlyLimit)
            return Problem(StatusCodes.Status429TooManyRequests, "preview_quota", "Too many previews in the last hour. Try again later.");
        // Only the newest preview is kept: the page shows one. A drawing still queued for an older one finds no row.
        await db.CardPreviews.Where(p => p.RequestedBy == user && p.CreatedAt < since).ExecuteDeleteAsync(ct);
        await db.CardPreviews.Where(p => p.RequestedBy == user && p.CreatedAt >= since && p.Image != null)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.Image, (byte[]?)null).SetProperty(p => p.Status, CardPreviewStatus.Failed)
                .SetProperty(p => p.Error, "Replaced by a newer preview."), ct);
        await db.CardPreviews.Where(p => p.RequestedBy == user && p.Status == CardPreviewStatus.Pending)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.Status, CardPreviewStatus.Failed).SetProperty(p => p.Error, "Replaced by a newer preview."), ct);
        var preview = new CardPreview
        {
            Id = ids.NewId(), OrgId = tenant.OrgId, RequestedBy = user, Language = req.Language, DesignJson = Normalized(req.Design).ToJson(),
        };
        db.CardPreviews.Add(preview);
        await db.SaveChangesAsync(ct);
        await scheduler.EnqueueAsync(PipelineKinds.CardPreview, preview.Id, PipelinePriority.Live, ct);
        await tx.CommitAsync(ct);
        return TypedResults.Json(CardPreviewView.From(preview), statusCode: StatusCodes.Status202Accepted);
    }

    /// <summary>Only the person who asked reads a preview; anyone else gets 404.</summary>
    private static async Task<IResult> GetPreviewAsync(Guid id, AppDbContext db, ICurrentRequest current, CancellationToken ct)
    {
        var preview = await db.CardPreviews.AsNoTracking().Where(p => p.Id == id && p.RequestedBy == current.UserId)
            .Select(p => new CardPreview { Id = p.Id, Status = p.Status, Width = p.Width, Height = p.Height, Error = p.Error }).SingleOrDefaultAsync(ct);
        return preview is null ? TypedResults.NotFound() : TypedResults.Ok(CardPreviewView.From(preview));
    }

    private static async Task<IResult> GetPreviewImageAsync(Guid id, AppDbContext db, ICurrentRequest current, HttpContext http, CancellationToken ct)
    {
        var image = await db.CardPreviews.AsNoTracking().Where(p => p.Id == id && p.RequestedBy == current.UserId && p.Status == CardPreviewStatus.Ready)
            .Select(p => p.Image).SingleOrDefaultAsync(ct);
        if (image is null) return TypedResults.NotFound();
        http.Response.Headers.ContentDisposition = "inline; filename=\"preview.png\"";
        return TypedResults.File(image, "image/png");
    }

    private static async Task<IResult> SaveOptionsAsync(SocialOptionsRequest req, AppDbContext db, ITenantContext tenant, AuditLog audit,
        JobPostService posts, TalentReservoirSettings settings, CancellationToken ct)
    {
        var org = await db.Organizations.SingleAsync(o => o.Id == tenant.OrgId, ct);
        var current = OrgSettings.FromJson(org.SettingsJson);
        if (current.SocialAnnounceFilled != req.AnnounceFilled)
        {
            org.SettingsJson = (current with { SocialAnnounceFilled = req.AnnounceFilled }).ToJson();
            audit.Record(AuditActions.SocialSettingsChanged, "organization", org.Id.ToString(), new { announceFilled = req.AnnounceFilled });
            await db.SaveChangesAsync(ct);
        }
        return await ListAsync(db, tenant, posts, settings, ct);
    }

    private static async Task<IResult> SaveAsync(string channel, SocialSettingsRequest req, AppDbContext db, ITenantContext tenant, IIdGenerator ids,
        IClock clock, AuditLog audit, SocialSecrets secrets, JobPostService posts, TalentReservoirSettings settings, HttpContext http, CancellationToken ct)
    {
        if (Channel(channel) is not { } c) return TypedResults.NotFound();
        var account = await db.SocialAccounts.SingleOrDefaultAsync(a => a.Channel == c, ct);
        var appId = Blank(req.AppId);
        var orgPage = c == SocialChannel.LinkedIn ? Blank(req.OrganizationId) : account?.ExternalId;
        var credentialsChange = Blank(req.AppSecret) is not null || appId != account?.AppId
                                || (c == SocialChannel.LinkedIn && orgPage != account?.ExternalId);
        // Changing the app or the page that posts go to is as sensitive as the secret itself.
        if (credentialsChange && AdminEndpoints.StepUpMissing(http, clock) is { } stepUp) return stepUp;
        if (Blank(req.PageUrl) is { } url && !PostRules.IsChannelUrl(c, url))
            return Invalid("pageUrl", $"Enter the page's https address on {(c == SocialChannel.Facebook ? "facebook.com" : "linkedin.com")}.");

        if (account is null)
        {
            account = new SocialAccount { Id = ids.NewId(), OrgId = tenant.OrgId, Channel = c };
            db.SocialAccounts.Add(account);
        }
        if (credentialsChange)
        {
            // Tokens belong to the old app or page: start over (the Worker will not use them again).
            account.Disconnect();
            account.AppId = appId;
            if (Blank(req.AppSecret) is { } secret) account.AppSecretEncrypted = secrets.Protect(account, SocialSecrets.Fields.AppSecret, secret);
            if (appId is null) account.AppSecretEncrypted = null;
            if (c == SocialChannel.LinkedIn) account.ExternalId = orgPage;
            audit.Record(AuditActions.SocialSettingsChanged, "social_account", account.Id.ToString(),
                new { channel = c.ToString(), appId, secretChanged = Blank(req.AppSecret) is not null, page = account.ExternalId });
        }
        account.PageUrl = Blank(req.PageUrl);
        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(View(c, account, posts, settings));
    }

    private static async Task<IResult> ConnectAsync(string channel, AppDbContext db, IClock clock, AuditLog audit, SocialSecrets secrets,
        ICurrentRequest current, TalentReservoirSettings settings, JobPostService posts, HttpContext http, CancellationToken ct)
    {
        if (Channel(channel) is not { } c) return TypedResults.NotFound();
        if (AdminEndpoints.StepUpMissing(http, clock) is { } stepUp) return stepUp;
        var account = await db.SocialAccounts.SingleOrDefaultAsync(a => a.Channel == c, ct);
        if (account is not { AppId: not null, AppSecretEncrypted.Length: > 0 })
            return Problem(StatusCodes.Status409Conflict, "not_configured", "Save the app ID and secret first.");
        if (c == SocialChannel.LinkedIn && !settings.Social.LinkedInApiEnabled)
            return Problem(StatusCodes.Status409Conflict, "manual_only", "LinkedIn API publishing is turned off on this server; LinkedIn posts are made by hand.");
        if (c == SocialChannel.LinkedIn && account.ExternalId is null)
            return Problem(StatusCodes.Status409Conflict, "not_configured", "Save the LinkedIn organization ID first.");

        var state = Base64Url(RandomNumberGenerator.GetBytes(32));
        var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        if (account.IsConnected)
            audit.Record(AuditActions.SocialDisconnected, "social_account", account.Id.ToString(), new { channel = c.ToString(), reason = "reconnect" });
        account.Disconnect(); // a new connection replaces the old one
        account.StateHash = SHA256.HashData(Encoding.ASCII.GetBytes(state));
        account.StateExpiresAt = clock.UtcNow + SocialAccount.AuthorizeLifetime;
        account.StateUserId = current.UserId;
        account.PendingEncrypted = secrets.ProtectPending(account, new SocialPending { Verifier = verifier });
        account.ConnectState = SocialConnectState.Authorizing;
        audit.Record(AuditActions.SocialConnectStarted, "social_account", account.Id.ToString(), new { channel = c.ToString() });
        await db.SaveChangesAsync(ct);

        var redirect = SocialLinks.RedirectUri(settings, c);
        var url = c == SocialChannel.Facebook
            ? FacebookClient.AuthorizeUrl(settings.Social, account.AppId, redirect, state, challenge)
            : LinkedInClient.AuthorizeUrl(settings.Social, account.AppId, redirect, state);
        return TypedResults.Ok(new ConnectStart(url.AbsoluteUri)); // ToString() would unescape the query
    }

    /// <summary>The browser came back from Facebook or LinkedIn; the app page posts what it got here (ADR 0017).</summary>
    private static async Task<IResult> CallbackAsync(string channel, SocialCallbackRequest req, AppDbContext db, IClock clock, AuditLog audit,
        SocialSecrets secrets, ICurrentRequest current, PipelineScheduler scheduler, JobPostService posts, TalentReservoirSettings settings, CancellationToken ct)
    {
        if (Channel(channel) is not { } c) return TypedResults.NotFound();
        var account = await db.SocialAccounts.SingleOrDefaultAsync(a => a.Channel == c, ct);
        var given = SHA256.HashData(Encoding.ASCII.GetBytes(req.State));
        if (account is not { ConnectState: SocialConnectState.Authorizing, StateHash: { } expected }
            || !CryptographicOperations.FixedTimeEquals(given, expected)
            || account.StateUserId != current.UserId
            || account.StateExpiresAt is not { } expires || expires < clock.UtcNow)
            return Problem(StatusCodes.Status400BadRequest, "invalid_state", "This sign-in did not start here, has expired or was already used. Start connecting again.");

        // Single use, whatever happens next.
        account.StateHash = null;
        account.StateExpiresAt = null;
        if (Blank(req.Code) is not { } code)
        {
            account.ClearFlow();
            account.ConnectState = SocialConnectState.Failed;
            account.LastError = Blank(req.Error) is "access_denied" or "user_cancelled_login" or "user_cancelled_authorize"
                ? "The sign-in was cancelled or permission was not given."
                : "The sign-in did not complete.";
            audit.Record(AuditActions.SocialConnectFailed, "social_account", account.Id.ToString(), new { channel = c.ToString() });
            await db.SaveChangesAsync(ct);
            return TypedResults.Ok(View(c, account, posts, settings));
        }
        var pending = secrets.UnprotectPending(account);
        account.PendingEncrypted = secrets.ProtectPending(account, pending with { Code = code });
        account.ConnectState = SocialConnectState.Exchanging;
        await db.SaveChangesAsync(ct);
        await scheduler.EnqueueAsync(PipelineKinds.SocialConnect, account.Id, PipelinePriority.Live, ct);
        return TypedResults.Ok(View(c, account, posts, settings));
    }

    private static async Task<IResult> ChoosePageAsync(string channel, ChoosePageRequest req, AppDbContext db, PipelineScheduler scheduler,
        AuditLog audit, ICurrentRequest current, JobPostService posts, TalentReservoirSettings settings, CancellationToken ct)
    {
        if (Channel(channel) is not SocialChannel.Facebook) return TypedResults.NotFound();
        var account = await db.SocialAccounts.SingleOrDefaultAsync(a => a.Channel == SocialChannel.Facebook, ct);
        if (account is not { ConnectState: SocialConnectState.ChoosingPage }) return Problem(StatusCodes.Status409Conflict, "not_choosing", "No Page choice is waiting.");
        // Where the organization's posts appear is the connecting Administrator's choice (security review L1).
        if (account.StateUserId != current.UserId)
            return Problem(StatusCodes.Status403Forbidden, "not_your_connection", "Only the Administrator who connected Facebook can choose the Page. Connect again to choose it yourself.");
        var choices = Choices(account);
        if (choices.All(p => p.Id != req.PageId)) return Invalid("pageId", "Choose one of the Pages listed.");
        account.ExternalId = req.PageId;
        account.ConnectState = SocialConnectState.Exchanging;
        audit.Record(AuditActions.SocialPageChosen, "social_account", account.Id.ToString(), new { channel = "Facebook", page = req.PageId });
        await db.SaveChangesAsync(ct);
        await scheduler.EnqueueAsync(PipelineKinds.SocialConnect, account.Id, PipelinePriority.Live, ct);
        return TypedResults.Ok(View(SocialChannel.Facebook, account, posts, settings));
    }

    private static async Task<IResult> CheckAsync(string channel, AppDbContext db, PipelineScheduler scheduler, JobPostService posts,
        TalentReservoirSettings settings, CancellationToken ct)
    {
        if (Channel(channel) is not { } c) return TypedResults.NotFound();
        var account = await db.SocialAccounts.AsNoTracking().SingleOrDefaultAsync(a => a.Channel == c, ct);
        if (account is not { IsConnected: true }) return Problem(StatusCodes.Status409Conflict, "not_connected", "Connect the page first.");
        await scheduler.EnqueueAsync(PipelineKinds.SocialCheck, account.Id, PipelinePriority.Live, ct);
        return TypedResults.Accepted((string?)null, View(c, account, posts, settings));
    }

    private static async Task<IResult> DisconnectAsync(string channel, AppDbContext db, AuditLog audit, JobPostService posts,
        TalentReservoirSettings settings, CancellationToken ct)
    {
        if (Channel(channel) is not { } c) return TypedResults.NotFound();
        var account = await db.SocialAccounts.SingleOrDefaultAsync(a => a.Channel == c, ct);
        if (account is null) return TypedResults.Ok(View(c, null, posts, settings));
        account.Disconnect();
        audit.Record(AuditActions.SocialDisconnected, "social_account", account.Id.ToString(), new { channel = c.ToString() });
        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(View(c, account, posts, settings));
    }

    // ---- helpers ---------------------------------------------------------------------------------

    internal static SocialChannel? Channel(string value) => value switch { "facebook" => SocialChannel.Facebook, "linkedin" => SocialChannel.LinkedIn, _ => null };

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static List<SocialLinks.PageChoice> Choices(SocialAccount a) =>
        a.PageChoicesJson is null ? [] : JsonSerializer.Deserialize<List<SocialLinks.PageChoice>>(a.PageChoicesJson) ?? [];

    internal static SocialAccountView View(SocialChannel c, SocialAccount? a, JobPostService posts, TalentReservoirSettings settings) => new(
        c.ToString().ToLowerInvariant(),
        posts.CapabilityOf(c, a),
        a?.ConnectState ?? SocialConnectState.None,
        a?.AppId,
        a?.AppSecretEncrypted is { Length: > 0 },
        c == SocialChannel.LinkedIn ? a?.ExternalId : a?.IsConnected == true ? a.ExternalId : null,
        a?.IsConnected == true ? a.DisplayName : null,
        a?.PageUrl,
        a?.ConnectState == SocialConnectState.ChoosingPage ? Choices(a) : [],
        a?.LastCheckAt,
        a?.LastError,
        a?.TokenExpiresAt,
        c == SocialChannel.Facebook || settings.Social.LinkedInApiEnabled,
        SocialLinks.RedirectUri(settings, c).ToString());

    // ---- contracts -------------------------------------------------------------------------------

    public sealed record SocialOverview(List<SocialAccountView> Channels, bool AnnounceFilled);

    /// <param name="ApiAvailable">False for LinkedIn while the server's LinkedIn API flag is off: manual posting only.</param>
    /// <param name="RedirectUri">The address to register in the Meta or LinkedIn app as the OAuth redirect.</param>
    public sealed record SocialAccountView(string Channel, SocialCapability Capability, SocialConnectState ConnectState, string? AppId, bool HasAppSecret,
        string? PageId, string? PageName, string? PageUrl, List<SocialLinks.PageChoice> PageChoices, DateTimeOffset? LastCheckAt, string? LastError,
        DateTimeOffset? TokenExpiresAt, bool ApiAvailable, string RedirectUri);

    public sealed record SocialOptionsRequest(bool AnnounceFilled);

    /// <param name="Defaults">The built-in wording per layout and language, shown as placeholders.</param>
    public sealed record CardSettings(CardDesign Design, Dictionary<string, Dictionary<string, CardWords>> Defaults,
        List<CardHighlight> DefaultHighlights, List<string> Icons, List<string> Layouts, List<string> Sizes)
    {
        public static CardSettings From(CardDesign design) => new(design,
            CardDesign.Layouts.ToDictionary(l => l, l => PostRules.Languages.ToDictionary(lang => lang, lang => CardWords.Default(lang, l))),
            [.. CardHighlight.Defaults], [.. CardDesign.Icons], [.. CardDesign.Layouts], [.. CardDesign.Sizes]);
    }

    public sealed record CardPreviewRequest(CardDesign Design, string Language);

    public sealed record CardPreviewView(Guid Id, CardPreviewStatus Status, int? Width, int? Height, string? Error)
    {
        public static CardPreviewView From(CardPreview p) => new(p.Id, p.Status, p.Width, p.Height, p.Error);
    }

    public sealed class CardDesignValidator : AbstractValidator<CardDesign>
    {
        public CardDesignValidator() => RuleFor(x => x).Custom((design, context) =>
        {
            var errors = new Dictionary<string, string>();
            design.Validate(errors, "");
            foreach (var (key, message) in errors) context.AddFailure(key.TrimStart('.'), message);
        });
    }

    public sealed class CardPreviewRequestValidator : AbstractValidator<CardPreviewRequest>
    {
        public CardPreviewRequestValidator()
        {
            RuleFor(x => x.Language).Must(PostRules.IsLanguage).WithMessage("Unknown language.");
            RuleFor(x => x.Design).NotNull().SetValidator(new CardDesignValidator());
        }
    }
    public sealed record SocialSettingsRequest(string? AppId, string? AppSecret, string? OrganizationId, string? PageUrl);
    public sealed record SocialCallbackRequest(string State, string? Code, string? Error);
    public sealed record ChoosePageRequest(string PageId);
    public sealed record ConnectStart(string AuthorizeUrl);

    public sealed class SocialOptionsValidator : AbstractValidator<SocialOptionsRequest>;

    public sealed class SocialSettingsValidator : AbstractValidator<SocialSettingsRequest>
    {
        public SocialSettingsValidator()
        {
            RuleFor(x => x.AppId).MaximumLength(SocialAccount.MaxAppIdLength).Matches("^[A-Za-z0-9_-]*$").WithMessage("Use the app ID exactly as shown (letters, digits, - and _).");
            RuleFor(x => x.AppSecret).MaximumLength(200).Matches("^[\\x21-\\x7E]*$").WithMessage("The secret contains characters an app secret cannot have.");
            RuleFor(x => x.OrganizationId).MaximumLength(20).Matches("^[0-9]*$").WithMessage("The LinkedIn organization ID is a number (from the page's admin address).");
            RuleFor(x => x.PageUrl).MaximumLength(SocialAccount.MaxUrlLength);
        }
    }

    public sealed class SocialCallbackValidator : AbstractValidator<SocialCallbackRequest>
    {
        public SocialCallbackValidator()
        {
            RuleFor(x => x.State).NotEmpty().MaximumLength(100);
            RuleFor(x => x.Code).MaximumLength(2000);
            RuleFor(x => x.Error).MaximumLength(200);
        }
    }

    public sealed class ChoosePageValidator : AbstractValidator<ChoosePageRequest>
    {
        public ChoosePageValidator() => RuleFor(x => x.PageId).NotEmpty().MaximumLength(40).Matches("^[0-9]+$");
    }
}
