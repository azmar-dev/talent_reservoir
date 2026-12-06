using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TalentReservoir.Api.Security;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Media;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Media;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Security;
using static TalentReservoir.Api.Endpoints.EndpointHelpers;

namespace TalentReservoir.Api.Endpoints;

/// <summary>
/// Companies inside the organization's group (ADR 0026). Admins manage them; every signed-in user may list them
/// (names and prefixes only), for the job form and the job filters.
/// </summary>
public static class CompanyEndpoints
{
    /// <summary>Logo slots a company has; the browser icon stays the group's.</summary>
    public static readonly IReadOnlyDictionary<string, MediaPurpose> Slots = new Dictionary<string, MediaPurpose>(StringComparer.Ordinal)
    {
        ["logo-light"] = MediaPurpose.LogoLight,
        ["logo-dark"] = MediaPurpose.LogoDark,
    };

    public static IEndpointRouteBuilder MapCompanyEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/companies", ListAsync).WithTags("Companies").RequireAuthorization(Policies.SignedIn)
            .Produces<List<CompanyOption>>().WithName("ListCompanies");

        var admin = app.MapGroup("/api/admin/companies").WithTags("Companies").RequireAuthorization(Policies.Admin);
        admin.MapGet("/", AdminListAsync).Produces<List<CompanyView>>().WithName("ListCompaniesAdmin");
        var body = admin.MapGroup("").WithMetadata(new BodySizeLimit(16 * 1024));
        body.MapPost("/", CreateAsync).Validate<CompanyRequest>().Produces<CompanyView>(StatusCodes.Status201Created).WithName("CreateCompany");
        body.MapPut("/{id:guid}", UpdateAsync).Validate<CompanyRequest>().Produces<CompanyView>().WithName("UpdateCompany");
        admin.MapDelete("/{id:guid}", DeleteAsync).Produces(StatusCodes.Status204NoContent).Produces(StatusCodes.Status409Conflict).WithName("DeleteCompany");
        admin.MapGet("/{id:guid}/images", ListImagesAsync).Produces<List<BrandingEndpoints.BrandingImageSlot>>().WithName("ListCompanyImages");
        admin.MapPost("/{id:guid}/images/{slot}", UploadImageAsync)
            .Produces<BrandingEndpoints.BrandingImageInfo>(StatusCodes.Status202Accepted).WithName("UploadCompanyImage")
            .WithSummary("Body: the image bytes (PNG, JPEG or WebP, max 5 MB). Scanned and re-encoded before it is shown.");
        admin.MapDelete("/{id:guid}/images/{slot}", RemoveImageAsync).WithName("RemoveCompanyImage");
        return app;
    }

    // ---- handlers --------------------------------------------------------------------------------

    private static async Task<IResult> ListAsync(AppDbContext db, CancellationToken ct) =>
        TypedResults.Ok(await db.Companies.AsNoTracking().OrderBy(c => c.Name)
            .Select(c => new CompanyOption(c.Id, c.Name, c.JobCodePrefix, c.Archived)).ToListAsync(ct));

    private static async Task<IResult> AdminListAsync(AppDbContext db, CancellationToken ct)
    {
        var companies = await db.Companies.AsNoTracking().OrderBy(c => c.Name).ToListAsync(ct);
        var jobs = await db.Jobs.AsNoTracking().Where(j => j.CompanyId != null).GroupBy(j => j.CompanyId!.Value)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        return TypedResults.Ok(companies.Select(c => CompanyView.From(c, jobs.GetValueOrDefault(c.Id))).ToList());
    }

    private static async Task<IResult> CreateAsync(CompanyRequest req, AppDbContext db, ITenantContext tenant, IIdGenerator ids, AuditLog audit, CancellationToken ct)
    {
        if (await ConflictAsync(req, null, db, tenant, ct) is { } conflict) return conflict;
        var company = new Company
        {
            Id = ids.NewId(), OrgId = tenant.OrgId, Name = req.Name.Trim(), JobCodePrefix = req.JobCodePrefix,
            SettingsJson = req.ToSettings(null).ToJson(), Archived = req.Archived,
        };
        db.Companies.Add(company);
        audit.Record(AuditActions.CompanyCreated, "company", company.Id.ToString(), new { name = company.Name, prefix = company.JobCodePrefix });
        return await SaveAsync(db, ct) ?? TypedResults.Created($"/api/admin/companies/{company.Id}", CompanyView.From(company, 0));
    }

    private static async Task<IResult> UpdateAsync(Guid id, CompanyRequest req, AppDbContext db, ITenantContext tenant, AuditLog audit, CancellationToken ct)
    {
        var company = await db.Companies.SingleOrDefaultAsync(c => c.Id == id, ct);
        if (company is null) return TypedResults.NotFound();
        if (await ConflictAsync(req, id, db, tenant, ct) is { } conflict) return conflict;
        var before = new { company.Name, company.JobCodePrefix, company.SettingsJson, company.Archived };
        company.Name = req.Name.Trim();
        company.JobCodePrefix = req.JobCodePrefix; // new jobs only: existing Job IDs keep theirs
        company.SettingsJson = req.ToSettings(CompanySettings.FromJson(company.SettingsJson)).ToJson();
        company.Archived = req.Archived;
        audit.Record(AuditActions.CompanyUpdated, "company", company.Id.ToString(),
            new { before, after = new { company.Name, company.JobCodePrefix, company.SettingsJson, company.Archived } });
        var jobs = await db.Jobs.CountAsync(j => j.CompanyId == id, ct);
        return await SaveAsync(db, ct) ?? TypedResults.Ok(CompanyView.From(company, jobs));
    }

    /// <summary>Only a company nothing refers to can be deleted; one with jobs, images or pages is archived instead.</summary>
    private static async Task<IResult> DeleteAsync(Guid id, AppDbContext db, ITenantContext tenant, AuditLog audit, CancellationToken ct)
    {
        var company = await db.Companies.SingleOrDefaultAsync(c => c.Id == id, ct);
        if (company is null) return TypedResults.NotFound();
        // One transaction under the company's slot locks: no upload can slip in between the checks and the delete.
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        foreach (var purpose in Slots.Values) await MediaSlotLock.AcquireAsync(db, tenant.OrgId, id, purpose, ct);
        if (await db.Jobs.AnyAsync(j => j.CompanyId == id, ct)) return InUse("This company has jobs. Archive it instead: its jobs and their history stay.");
        if (await db.MediaAssets.AnyAsync(m => m.CompanyId == id && (m.Active || m.Status == MediaStatus.Pending), ct))
            return InUse("Remove the company's logos first, or archive it.");
        // Old uploads that are no longer shown (and never will be: only pending ones are activated) stay for the orphan
        // sweep, as the group's: the foreign key needs it.
        await db.MediaAssets.Where(m => m.CompanyId == id && !m.Active && m.Status != MediaStatus.Pending)
            .ExecuteUpdateAsync(u => u.SetProperty(m => m.CompanyId, (Guid?)null), ct);
        db.Companies.Remove(company);
        audit.Record(AuditActions.CompanyDeleted, "company", company.Id.ToString(), new { name = company.Name, prefix = company.JobCodePrefix });
        if (await SaveAsync(db, ct) is { } failed) return failed;
        await tx.CommitAsync(ct);
        return TypedResults.NoContent();

        static IResult InUse(string detail) => Problem(StatusCodes.Status409Conflict, "company_in_use", detail);
    }

    private static async Task<IResult> ListImagesAsync(Guid id, AppDbContext db, BrandingImages images, CancellationToken ct)
    {
        if (!await db.Companies.AnyAsync(c => c.Id == id, ct)) return TypedResults.NotFound();
        var states = await images.StatesAsync(ct, id);
        return TypedResults.Ok(states.Where(s => Slots.Values.Contains(s.Purpose)).Select(s => new BrandingEndpoints.BrandingImageSlot(
            Slots.Single(kv => kv.Value == s.Purpose).Key, BrandingEndpoints.Info(s.Active), BrandingEndpoints.Info(s.Latest))).ToList());
    }

    private static async Task<IResult> UploadImageAsync(Guid id, string slot, HttpContext http, AppDbContext db, BrandingImages images, CancellationToken ct)
    {
        if (!Slots.TryGetValue(slot, out var purpose) || !await db.Companies.AnyAsync(c => c.Id == id, ct)) return TypedResults.NotFound();
        return await BrandingEndpoints.UploadAsync(http, (body, type) => images.UploadAsync(purpose, body, type, ct, id));
    }

    private static async Task<IResult> RemoveImageAsync(Guid id, string slot, AppDbContext db, BrandingImages images, CancellationToken ct)
    {
        if (!Slots.TryGetValue(slot, out var purpose) || !await db.Companies.AnyAsync(c => c.Id == id, ct)) return TypedResults.NotFound();
        await images.RemoveAsync(purpose, ct, id);
        return TypedResults.NoContent();
    }

    /// <summary>The prefix must differ from the group's and every other company's: Job IDs say whose job it is.</summary>
    private static async Task<IResult?> ConflictAsync(CompanyRequest req, Guid? self, AppDbContext db, ITenantContext tenant, CancellationToken ct)
    {
        var group = OrgSettings.FromJson(await db.Organizations.AsNoTracking().Where(o => o.Id == tenant.OrgId).Select(o => o.SettingsJson).SingleAsync(ct));
        if (req.JobCodePrefix == group.JobCodePrefix) return Invalid("jobCodePrefix", "The group's own jobs use this prefix. Choose another.");
        if (await db.Companies.AnyAsync(c => c.Id != self && c.JobCodePrefix == req.JobCodePrefix, ct))
            return Invalid("jobCodePrefix", "Another company uses this prefix.");
        // A prefix stays with whoever issued Job IDs under it: those IDs must keep naming one owner (ADR 0026).
        if (await db.Jobs.AnyAsync(j => j.CodePrefix == req.JobCodePrefix && (j.CompanyId == null || j.CompanyId != self), ct))
            return Invalid("jobCodePrefix", "Earlier jobs of the group or another company have Job IDs with this prefix. Choose another.");
        var name = req.Name.Trim();
        if (await db.Companies.AnyAsync(c => c.Id != self && c.Name == name, ct)) return Invalid("name", "Another company has this name.");
        return null;
    }

    /// <summary>Saves; a unique-index race (two Admins at once) is reported like the checks above.</summary>
    private static async Task<IResult?> SaveAsync(AppDbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return null;
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            return Problem(StatusCodes.Status409Conflict, "company_conflict", "Another company has this name or prefix. Reload and try again.");
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.ForeignKeyViolation })
        {
            return Problem(StatusCodes.Status409Conflict, "company_in_use", "Something was added to this company meanwhile. Reload and try again.");
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.CheckViolation })
        {
            return Problem(StatusCodes.Status400BadRequest, "invalid", "The request was not valid.");
        }
    }

    // ---- contracts -------------------------------------------------------------------------------

    public sealed record CompanyOption(Guid Id, string Name, string JobCodePrefix, bool Archived);

    public sealed record CompanyView(Guid Id, string Name, string JobCodePrefix, bool Archived, string? DisplayName, string? PrimaryColor,
        string? AccentColor, string? CareersEmail, int Jobs, DateTimeOffset CreatedAt)
    {
        public static CompanyView From(Company c, int jobs)
        {
            var s = CompanySettings.FromJson(c.SettingsJson);
            return new(c.Id, c.Name, c.JobCodePrefix, c.Archived, s.DisplayName, s.PrimaryColor, s.AccentColor, s.CareersEmail, jobs, c.CreatedAt);
        }
    }

    /// <param name="DisplayName">The name on posts; empty uses <paramref name="Name"/>.</param>
    /// <param name="PrimaryColor">Empty uses the group's colour; so do the accent colour and the careers email.</param>
    public sealed record CompanyRequest(string Name, string JobCodePrefix, string? DisplayName, string? PrimaryColor, string? AccentColor,
        string? CareersEmail, bool Archived = false)
    {
        /// <summary>Keeps what this form does not edit (the company's post image design).</summary>
        public CompanySettings ToSettings(CompanySettings? current) => (current ?? new CompanySettings()) with
        {
            DisplayName = Blank(DisplayName),
            PrimaryColor = Blank(PrimaryColor)?.ToUpperInvariant(),
            AccentColor = Blank(AccentColor)?.ToUpperInvariant(),
            CareersEmail = Blank(CareersEmail),
        };

        private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }

    public sealed class CompanyRequestValidator : AbstractValidator<CompanyRequest>
    {
        public CompanyRequestValidator()
        {
            RuleFor(x => x.Name).NotEmpty().MaximumLength(Company.MaxNameLength).Must(n => !n.Any(char.IsControl)).WithMessage("One line, no control characters.");
            RuleFor(x => x.JobCodePrefix).NotEmpty().Matches(@"^[A-Z]{2,6}\z").WithMessage("2–6 capital letters A–Z.");
            RuleFor(x => x).Custom((r, context) =>
            {
                var errors = new Dictionary<string, string>();
                r.ToSettings(null).Validate(errors);
                foreach (var (key, message) in errors) context.AddFailure(key, message);
            });
        }
    }
}
