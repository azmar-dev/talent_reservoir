using Microsoft.EntityFrameworkCore;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Infrastructure.Pipeline;
using TalentReservoir.Domain.Jobs;
using TalentReservoir.Domain.Media;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Social;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Storage;

namespace TalentReservoir.Infrastructure.Social;

/// <summary>
/// Draws a card preview for Admin → Social (ADR 0025): the design from the form, the organization's branding and logo,
/// and a sample job, through the same request builder as real posts.
/// </summary>
public sealed class CardPreviewStage(AppDbContext db, ITenantContext tenant, JobCardRenderer renderer, IObjectStore store, IClock clock) : IPipelineStage
{
    public string Kind => PipelineKinds.CardPreview;

    /// <summary>The sample job: no real job, and nothing that names an organization (rule 15).</summary>
    public static CardJob SampleJob(string lang) => lang switch
    {
        "ar" => new CardJob("محاسب أول", "JOB-0000-0000", "المكتب الرئيسي", EmploymentType.FullTime),
        "ckb" => new CardJob("ژمێریاری باڵا", "JOB-0000-0000", "نووسینگەی سەرەکی", EmploymentType.FullTime),
        _ => new CardJob("Senior Accountant", "JOB-0000-0000", "Main office", EmploymentType.FullTime),
    };

    public async Task<StageOutcome> RunAsync(Guid entityId, short priority, CancellationToken ct)
    {
        var preview = await db.CardPreviews.AsNoTracking().Where(p => p.Id == entityId)
            .Select(p => new { p.Status, p.Language, p.DesignJson, p.CreatedAt }).SingleOrDefaultAsync(ct);
        if (preview is null || preview.Status != CardPreviewStatus.Pending) return StageOutcome.Done;
        if (clock.UtcNow - preview.CreatedAt > CardPreview.MaxWait)
        {
            await FailAsync(entityId, "The preview took too long. Change something to try again.", ct);
            return StageOutcome.Done;
        }
        var org = await db.Organizations.AsNoTracking().Where(o => o.Id == tenant.OrgId).Select(o => new { o.Name, o.SettingsJson }).SingleAsync(ct);
        var settings = OrgSettings.FromJson(org.SettingsJson);
        var design = CardDesign.FromJson(preview.DesignJson);
        var (primary, _) = JobCardRequests.Colours(design, settings.Branding);
        string? logo = null;
        if (design.ShowLogo)
        {
            var logos = await db.MediaAssets.AsNoTracking()
                .Where(m => (m.Purpose == MediaPurpose.LogoLight || m.Purpose == MediaPurpose.LogoDark) && m.CompanyId == null && m.Active && m.Status == MediaStatus.Ready)
                .Select(m => new { m.Purpose, m.ResultKey }).ToListAsync(ct);
            var key = JobCardRequests.LogoPreference(design, primary)
                .Select(p => logos.FirstOrDefault(l => l.Purpose == p)?.ResultKey).FirstOrDefault(k => k is not null);
            if (key is not null) logo = Convert.ToBase64String(await store.ReadAllAsync(Buckets.Media, key, PostRenderStage.MaxLogoBytes, ct));
        }
        var request = JobCardRequests.Build(design, settings, org.Name, SampleJob(preview.Language), preview.Language, SocialChannel.Facebook, logo);
        try
        {
            var png = await renderer.RenderAsync(request, ct);
            if (png.Length > CardPreview.MaxImageBytes) throw new ImageRejectedException("The image is too large.");
            await db.CardPreviews.Where(p => p.Id == entityId && p.Status == CardPreviewStatus.Pending)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.Status, CardPreviewStatus.Ready).SetProperty(p => p.Image, png)
                    .SetProperty(p => p.Width, request.Width).SetProperty(p => p.Height, request.Height).SetProperty(p => p.UpdatedAt, clock.UtcNow), ct);
        }
        catch (ImageRejectedException e)
        {
            await FailAsync(entityId, e.Message, ct);
        }
        return StageOutcome.Done;
    }

    private Task<int> FailAsync(Guid id, string error, CancellationToken ct)
    {
        var safe = error.Length <= CardPreview.MaxErrorLength ? error : error[..CardPreview.MaxErrorLength];
        return db.CardPreviews.Where(p => p.Id == id && p.Status == CardPreviewStatus.Pending)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.Status, CardPreviewStatus.Failed).SetProperty(p => p.Error, safe).SetProperty(p => p.UpdatedAt, clock.UtcNow), ct);
    }

    public Task GiveUpAsync(Guid entityId, string reason, CancellationToken ct) =>
        FailAsync(entityId, "The preview could not be drawn. Try again in a moment.", ct);
}
