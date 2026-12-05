using System.Text.Json;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Api.Security;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Pipeline;
using TalentReservoir.Domain.Search;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Pipeline;
using TalentReservoir.Infrastructure.Search;
using TalentReservoir.Infrastructure.Security;
using static TalentReservoir.Api.Endpoints.EndpointHelpers;

namespace TalentReservoir.Api.Endpoints;

/// <summary>
/// Reservoir search (doc 05 §7): proxied to Meilisearch with the org (and a HiringManager's jobs) enforced on the server;
/// deep text search in Postgres (§5); saved searches per user; Admin → Search status and rebuild (§4).
/// </summary>
public static class SearchEndpoints
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IEndpointRouteBuilder MapSearchEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/search").WithTags("Search").RequireAuthorization(Policies.SignedIn).WithMetadata(new BodySizeLimit(16 * 1024));
        g.MapPost("/candidates", SearchAsync).Validate<SearchRequest>().Produces<SearchResult>().WithName("SearchCandidates");
        g.MapPost("/text", TextAsync).Validate<TextSearchRequest>().RequireRateLimiting(AuthSetup.SearchTextRateLimit)
            .Produces<TextSearchResult>().WithName("SearchCvText");
        g.MapGet("/saved", ListSavedAsync).Produces<List<SavedSearchView>>().WithName("ListSavedSearches");
        g.MapPost("/saved", CreateSavedAsync).Validate<SavedSearchRequest>().Produces<SavedSearchView>(StatusCodes.Status201Created).WithName("CreateSavedSearch");
        g.MapPut("/saved/{id:guid}", UpdateSavedAsync).Validate<SavedSearchRequest>().Produces<SavedSearchView>().WithName("UpdateSavedSearch");
        g.MapDelete("/saved/{id:guid}", DeleteSavedAsync).Produces(StatusCodes.Status204NoContent).WithName("DeleteSavedSearch");
        g.MapPost("/saved/{id:guid}/seen", SeenSavedAsync).Produces(StatusCodes.Status204NoContent).WithName("MarkSavedSearchSeen");

        var admin = app.MapGroup("/api/admin/search").WithTags("Search").RequireAuthorization(Policies.Admin).WithMetadata(new BodySizeLimit(1024));
        admin.MapGet("", StatusAsync).Produces<SearchStatus>().WithName("GetSearchStatus");
        admin.MapPost("/reindex", ReindexAsync).Produces(StatusCodes.Status202Accepted).WithName("ReindexSearch");
        return app;
    }

    /// <param name="Alert">A daily email digest of new matches, and a "new" count in the app (ADR 0020).</param>
    public sealed record SavedSearchRequest(string Name, SearchRequest Query, bool Alert = false);

    /// <param name="NewCount">Alerting searches only: candidates received since the owner last opened it; null when not
    /// alerting or search is unavailable.</param>
    public sealed record SavedSearchView(Guid Id, string Name, SearchRequest Query, bool Alert, int? NewCount, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt);

    public sealed record SearchStatus(bool Available, int PendingChanges, int? IndexedCandidates, bool RebuildQueued);

    private static SearchViewer Viewer(HttpContext http, ICurrentRequest current) =>
        new(current.UserId ?? throw new InvalidOperationException("No signed-in user."), http.User.IsInRole(Roles.Admin) || http.User.IsInRole(Roles.Recruiter));

    private static IResult Unavailable() => Problem(StatusCodes.Status503ServiceUnavailable, "search_unavailable", "Search is unavailable right now. Try again shortly.");

    private static async Task<IResult> SearchAsync(SearchRequest req, HttpContext http, ICurrentRequest current, CandidateSearch search, CancellationToken ct)
    {
        try
        {
            return TypedResults.Ok(await search.SearchAsync(Viewer(http, current), req, ct));
        }
        catch (MeiliException)
        {
            return Unavailable();
        }
    }

    private static async Task<IResult> TextAsync(TextSearchRequest req, HttpContext http, ICurrentRequest current, TextSearch search, CancellationToken ct)
    {
        try
        {
            return TypedResults.Ok(await search.SearchAsync(Viewer(http, current), req, ct));
        }
        catch (TextSearchTooBroadException)
        {
            return Problem(StatusCodes.Status422UnprocessableEntity, "search_too_broad",
                "This text appears in too many CVs to search for. Use a longer or more specific phrase.");
        }
    }

    private static async Task<IResult> ListSavedAsync(HttpContext http, ICurrentRequest current, AppDbContext db, SavedSearchCounter counter, CancellationToken ct)
    {
        var user = current.UserId!.Value;
        var rows = await db.SavedSearches.AsNoTracking().Where(s => s.UserId == user).OrderBy(s => s.Name).ToListAsync(ct);
        var viewer = Viewer(http, current);
        var views = new List<SavedSearchView>(rows.Count);
        var searchUp = true;
        foreach (var s in rows)
        {
            int? count = null;
            if (s.AlertEnabled && searchUp)
            {
                try
                {
                    count = await counter.CountSinceAsync(viewer, s.QueryJson, s.SeenAt ?? s.CreatedAt, ct);
                }
                catch (MeiliException)
                {
                    searchUp = false; // the list still works; the counts come back with search
                }
            }
            views.Add(View(s, count));
        }
        return TypedResults.Ok(views);
    }

    private static async Task<IResult> SeenSavedAsync(Guid id, ICurrentRequest current, AppDbContext db, IClock clock, CancellationToken ct)
    {
        var user = current.UserId!.Value;
        var now = clock.UtcNow;
        var updated = await db.SavedSearches.Where(s => s.Id == id && s.UserId == user).ExecuteUpdateAsync(u => u.SetProperty(s => s.SeenAt, now), ct);
        return updated == 0 ? TypedResults.NotFound() : TypedResults.NoContent();
    }

    private static async Task<bool> TooManyAlertsAsync(AppDbContext db, Guid user, Guid? except, CancellationToken ct) =>
        await db.SavedSearches.CountAsync(s => s.UserId == user && s.AlertEnabled && s.Id != except, ct) >= SavedSearch.MaxAlertsPerUser;

    private static IResult TooManyAlerts() =>
        Problem(StatusCodes.Status422UnprocessableEntity, "too_many_alerts", $"You can have alerts on up to {SavedSearch.MaxAlertsPerUser} saved searches.");

    private static async Task<IResult> CreateSavedAsync(SavedSearchRequest req, ICurrentRequest current, AppDbContext db, IIdGenerator ids, IClock clock, CancellationToken ct)
    {
        var user = current.UserId!.Value;
        var name = req.Name.Trim();
        if (await db.SavedSearches.CountAsync(s => s.UserId == user, ct) >= SavedSearch.MaxPerUser)
            return Problem(StatusCodes.Status422UnprocessableEntity, "too_many_saved_searches", $"You can keep up to {SavedSearch.MaxPerUser} saved searches.");
        if (await db.SavedSearches.AnyAsync(s => s.UserId == user && s.Name == name, ct))
            return Problem(StatusCodes.Status409Conflict, "name_taken", "You already have a saved search with this name.");
        if (req.Alert && await TooManyAlertsAsync(db, user, null, ct)) return TooManyAlerts();
        var now = clock.UtcNow;
        var saved = new SavedSearch
        {
            Id = ids.NewId(), UserId = user, Name = name, QueryJson = JsonSerializer.Serialize(req.Query, Json), CreatedAt = now, UpdatedAt = now, AlertEnabled = req.Alert,
        };
        saved.ResetAlert(now);
        db.SavedSearches.Add(saved);
        if (!await SaveUniqueAsync(db, ct)) return NameTaken();
        return TypedResults.Created($"/api/search/saved/{saved.Id}", View(saved, req.Alert ? 0 : null));
    }

    private static async Task<IResult> UpdateSavedAsync(Guid id, SavedSearchRequest req, ICurrentRequest current, AppDbContext db, IClock clock, CancellationToken ct)
    {
        var user = current.UserId!.Value;
        var saved = await db.SavedSearches.SingleOrDefaultAsync(s => s.Id == id && s.UserId == user, ct);
        if (saved is null) return TypedResults.NotFound();
        var name = req.Name.Trim();
        if (await db.SavedSearches.AnyAsync(s => s.UserId == user && s.Name == name && s.Id != id, ct))
            return Problem(StatusCodes.Status409Conflict, "name_taken", "You already have a saved search with this name.");
        if (req.Alert && !saved.AlertEnabled && await TooManyAlertsAsync(db, user, id, ct)) return TooManyAlerts();
        var now = clock.UtcNow;
        var query = JsonSerializer.Serialize(req.Query, Json);
        // A changed query, or alerts just turned on, count from now: older matches are not "new".
        if (query != JsonSerializer.Serialize(JsonSerializer.Deserialize<SearchRequest>(saved.QueryJson, Json), Json) || (req.Alert && !saved.AlertEnabled))
            saved.ResetAlert(now);
        saved.Name = name;
        saved.QueryJson = query;
        saved.AlertEnabled = req.Alert;
        saved.UpdatedAt = now;
        if (!await SaveUniqueAsync(db, ct)) return NameTaken();
        return TypedResults.Ok(View(saved, null));
    }

    private static async Task<IResult> DeleteSavedAsync(Guid id, ICurrentRequest current, AppDbContext db, CancellationToken ct)
    {
        var user = current.UserId!.Value;
        var deleted = await db.SavedSearches.Where(s => s.Id == id && s.UserId == user).ExecuteDeleteAsync(ct);
        return deleted == 0 ? TypedResults.NotFound() : TypedResults.NoContent();
    }

    private static IResult NameTaken() => Problem(StatusCodes.Status409Conflict, "name_taken", "You already have a saved search with this name.");

    /// <summary>The unique index decides between two concurrent saves with the same name (review L9).</summary>
    private static async Task<bool> SaveUniqueAsync(AppDbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException e) when (e.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            return false;
        }
    }

    private static SavedSearchView View(SavedSearch s, int? newCount) =>
        new(s.Id, s.Name, JsonSerializer.Deserialize<SearchRequest>(s.QueryJson, Json) ?? new SearchRequest(), s.AlertEnabled, s.AlertEnabled ? newCount : null, s.CreatedAt, s.UpdatedAt);

    private static async Task<IResult> StatusAsync(AppDbContext db, ITenantContext tenant, MeiliClient meili, CancellationToken ct)
    {
        var pending = await db.SearchOutbox.CountAsync(ct);
        var queued = await db.PipelineJobs.AnyAsync(j => j.Kind == PipelineKinds.SearchReindex && (j.Status == PipelineJobStatus.Pending || j.Status == PipelineJobStatus.Running), ct);
        int? indexed = null;
        var available = true;
        try
        {
            var answer = await meili.SearchAsync(SearchSchema.Index, new System.Text.Json.Nodes.JsonObject
            {
                ["q"] = "", ["limit"] = 0, ["filter"] = $"org_id = {CandidateSearch.Quote(tenant.OrgId.ToString())}",
            }, ct);
            indexed = answer.TryGetProperty("estimatedTotalHits", out var n) ? n.GetInt32() : null;
        }
        catch (MeiliException)
        {
            available = false;
        }
        return TypedResults.Ok(new SearchStatus(available, pending, indexed, queued));
    }

    private static async Task<IResult> ReindexAsync(ITenantContext tenant, PipelineScheduler scheduler, AuditLog audit, AppDbContext db, CancellationToken ct)
    {
        await scheduler.EnqueueAsync(PipelineKinds.SearchReindex, tenant.OrgId, PipelinePriority.Live, ct);
        audit.Record(AuditActions.SearchReindexRequested, "organization", tenant.OrgId.ToString());
        await db.SaveChangesAsync(ct);
        return TypedResults.Accepted((string?)null);
    }

    public sealed class SearchRequestValidator : AbstractValidator<SearchRequest>
    {
        public SearchRequestValidator()
        {
            RuleFor(x => x.Q).MaximumLength(CandidateSearch.MaxQueryLength);
            RuleFor(x => x.PageSize).InclusiveBetween(1, CandidateSearch.MaxPageSize);
            RuleFor(x => x.Page).GreaterThanOrEqualTo(1);
            RuleFor(x => x).Must(x => (long)x.Page * x.PageSize <= SearchSchema.MaxTotalHits)
                .WithName("page").WithMessage($"Only the first {SearchSchema.MaxTotalHits} results can be paged through; refine the search.");
            RuleFor(x => x.Sort).Must(s => s is null || CandidateSearch.Sorts.ContainsKey(s)).WithMessage("Unknown sort.");
            RuleFor(x => x.Facets).Must(f => f is null || (f.Count <= 10 && f.All(CandidateSearch.Facets.ContainsKey))).WithMessage("Unknown facet.");
            RuleFor(x => x.Filters!).SetValidator(new FiltersValidator()).When(x => x.Filters is not null);
        }
    }

    public sealed class FiltersValidator : AbstractValidator<SearchFilters>
    {
        public FiltersValidator()
        {
            RuleFor(x => x.Skills).Must(ValidList).WithMessage(ListMessage);
            RuleFor(x => x.SkillsMode).Must(m => m is null or "all" or "any").WithMessage("Use \"all\" or \"any\".");
            RuleFor(x => x.EducationMinRank).InclusiveBetween(0, 5);
            RuleFor(x => x.DegreeFields).Must(ValidList).WithMessage(ListMessage);
            RuleFor(x => x.YearsMin).InclusiveBetween(0, 80);
            RuleFor(x => x.YearsMax).InclusiveBetween(0, 80);
            RuleFor(x => x.Languages).Must(ValidList).WithMessage(ListMessage);
            RuleFor(x => x.Certifications).Must(ValidList).WithMessage(ListMessage);
            RuleFor(x => x.Titles).Must(ValidList).WithMessage(ListMessage);
            RuleFor(x => x.Cities).Must(ValidList).WithMessage(ListMessage);
            RuleFor(x => x.Tags).Must(ValidList).WithMessage(ListMessage);
            RuleFor(x => x.JobIds).Must(j => j is null || j.Count <= CandidateSearch.MaxListItems).WithMessage(ListMessage);
            RuleFor(x => x.Status).Must(s => s is null || (s.Count <= 4 && s.All(CandidateSearch.StatusValues.Contains))).WithMessage("Unknown status.");
            RuleFor(x => x.MinFitScore).InclusiveBetween(0, 100);
            RuleFor(x => x.ReceivedFrom).InclusiveBetween(MinDate, MaxDate).When(x => x.ReceivedFrom is not null);
            RuleFor(x => x.ReceivedTo).InclusiveBetween(MinDate, MaxDate).When(x => x.ReceivedTo is not null);
            RuleFor(x => x.MinQualityScore).InclusiveBetween(0, 100);
            RuleFor(x => x).Must(x => x.ReceivedFrom is null || x.ReceivedTo is null || x.ReceivedFrom <= x.ReceivedTo)
                .WithName("receivedTo").WithMessage("The end date is before the start date.");
            RuleFor(x => x).Must(x => x.YearsMin is null || x.YearsMax is null || x.YearsMin <= x.YearsMax)
                .WithName("yearsMax").WithMessage("The maximum is below the minimum.");
        }

        private const string ListMessage = "Up to 20 values of up to 100 characters.";
        private static readonly DateOnly MinDate = new(1990, 1, 1);
        private static readonly DateOnly MaxDate = new(2200, 12, 31);

        private static bool ValidList(List<string>? values) =>
            values is null || (values.Count <= CandidateSearch.MaxListItems && values.All(v => v.Length <= CandidateSearch.MaxValueLength && !v.Any(char.IsControl)));
    }

    public sealed class TextSearchRequestValidator : AbstractValidator<TextSearchRequest>
    {
        public TextSearchRequestValidator()
        {
            RuleFor(x => x.Text).NotEmpty().MaximumLength(TextSearch.MaxLength).Must(t => !t.Any(char.IsControl)).WithMessage("Remove control characters.");
            RuleFor(x => x.Text).Must(t => t.Trim().Length >= TextSearch.MinPhraseLength)
                .WithMessage($"Enter at least {TextSearch.MinPhraseLength} characters.");
            RuleFor(x => x.Text).Must(t => t.Trim().Length >= TextSearch.MinContainsLength).When(x => x.Mode == "contains")
                .WithMessage($"Enter at least {TextSearch.MinContainsLength} characters to search inside words.");
            RuleFor(x => x.Mode).Must(m => m is null or "phrase" or "contains").WithMessage("Use \"phrase\" or \"contains\".");
            RuleFor(x => x.Page).InclusiveBetween(1, 200);
            RuleFor(x => x.PageSize).InclusiveBetween(1, TextSearch.MaxPageSize);
        }
    }

    public sealed class SavedSearchRequestValidator : AbstractValidator<SavedSearchRequest>
    {
        public SavedSearchRequestValidator()
        {
            RuleFor(x => x.Name).NotEmpty().MaximumLength(SavedSearch.MaxNameLength).Must(n => !n.Any(char.IsControl)).WithMessage("Remove control characters.");
            RuleFor(x => x.Query).NotNull().SetValidator(new SearchRequestValidator());
            RuleFor(x => x.Query).Must(q => JsonSerializer.Serialize(q, Json).Length <= SavedSearch.MaxQueryJsonLength).WithMessage("The search is too long to save.");
        }
    }
}
