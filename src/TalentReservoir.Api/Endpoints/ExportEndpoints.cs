using System.Globalization;
using Microsoft.EntityFrameworkCore;
using TalentReservoir.Api.Security;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Application.Export;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Persistence;
using TalentReservoir.Infrastructure.Search;
using TalentReservoir.Infrastructure.Security;
using static TalentReservoir.Api.Endpoints.EndpointHelpers;

namespace TalentReservoir.Api.Endpoints;

/// <summary>
/// Candidate CSV export (doc 06 §4, Phase 12): the current search, as a spreadsheet. Admins and Recruiters only, both
/// with contact details (decision 2026-12-05); Recruiters get at most <see cref="RecruiterMaxRows"/> rows. Every
/// export is audited with its size, never its contents. Cells are neutralised against formula injection
/// (<see cref="Csv"/>).
/// </summary>
public static class ExportEndpoints
{
    public const int RecruiterMaxRows = 500;
    public const int AdminMaxRows = SearchSchema.MaxTotalHits;

    /// <summary>Recruiter exports per rolling 24 hours: the row cap cannot be walked round by many small exports (review B-L1).</summary>
    public const int RecruiterMaxExportsPerDay = 10;

    private static readonly System.Text.Json.JsonSerializerOptions Json = new(System.Text.Json.JsonSerializerDefaults.Web);

    public static readonly string[] Columns =
    [
        "Code", "Name", "Email", "Phone", "Headline", "Current title", "City", "Country", "Years of experience", "Education",
        "Skills", "Languages", "Best fit score", "Quality score", "Status", "Tags", "Jobs", "First received", "Last received", "Times received",
    ];

    public static IEndpointRouteBuilder MapExportEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/candidates/export", ExportAsync)
            .WithTags("Candidates").RequireAuthorization(Policies.RecruiterOrAdmin).WithMetadata(new BodySizeLimit(16 * 1024))
            .Validate<SearchRequest>()
            .Produces(StatusCodes.Status200OK, contentType: "text/csv")
            .WithName("ExportCandidates");
        return app;
    }

    private static async Task<IResult> ExportAsync(SearchRequest req, HttpContext http, ICurrentRequest current, CandidateSearch search,
        AppDbContext db, AuditLog audit, IClock clock, CancellationToken ct)
    {
        var user = current.UserId ?? throw new InvalidOperationException("No signed-in user.");
        var isAdmin = http.User.IsInRole(Roles.Admin);
        var max = isAdmin ? AdminMaxRows : RecruiterMaxRows;
        if (!isAdmin)
        {
            var since = clock.UtcNow.AddDays(-1);
            var recent = await db.AuditLog.CountAsync(a => a.UserId == user && a.Action == AuditActions.CandidatesExported && a.At >= since, ct);
            if (recent >= RecruiterMaxExportsPerDay)
                return Problem(StatusCodes.Status429TooManyRequests, "export_quota",
                    $"You can export up to {RecruiterMaxExportsPerDay} times a day. Ask an administrator if you need more.");
        }
        // As the search does (review B-L2), not assumed from the policy.
        var viewer = new SearchViewer(user, http.User.IsInRole(Roles.Admin) || http.User.IsInRole(Roles.Recruiter));
        var hits = new List<SearchHit>();
        var total = 0;
        try
        {
            for (var page = 1; hits.Count < max; page++)
            {
                var result = await search.SearchAsync(viewer, req with { Page = page, PageSize = CandidateSearch.MaxPageSize, Facets = null }, ct);
                total = result.Total;
                hits.AddRange(result.Hits);
                if (result.Hits.Count < CandidateSearch.MaxPageSize || page >= result.TotalPages) break;
            }
        }
        catch (MeiliException)
        {
            return Problem(StatusCodes.Status503ServiceUnavailable, "search_unavailable", "Search is unavailable right now. Try again shortly.");
        }
        if (hits.Count > max) hits = hits[..max];

        // Contact details come from Postgres, the system of record (they are not in the search index).
        var ids = hits.Select(h => h.Id).ToList();
        var contacts = await db.Candidates.AsNoTracking().Where(c => ids.Contains(c.Id))
            .Select(c => new { c.Id, c.PrimaryEmail, c.PrimaryPhoneE164, c.LocationCountry })
            .ToDictionaryAsync(c => c.Id, ct);

        var rows = hits.Select(h =>
        {
            var c = contacts.GetValueOrDefault(h.Id);
            return (IReadOnlyList<string?>)
            [
                h.Code, h.FullName, c?.PrimaryEmail, c?.PrimaryPhoneE164, h.Headline, h.CurrentTitle, h.LocationCity, c?.LocationCountry,
                h.YearsExperience?.ToString("0.#", CultureInfo.InvariantCulture), h.EducationLevel,
                string.Join("; ", h.Skills), string.Join("; ", h.Languages),
                h.BestFitScore?.ToString(CultureInfo.InvariantCulture), h.GeneralQualityScore?.ToString(CultureInfo.InvariantCulture),
                h.Status, string.Join("; ", h.Tags), string.Join("; ", h.Jobs.Select(j => j.Label)),
                h.FirstSeenAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                h.LastSeenAt.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                h.TimesReceived.ToString(CultureInfo.InvariantCulture),
            ];
        }).ToList();

        // Audited before the file leaves: size and shape of the export, never names or the query text (rule 9).
        await audit.RecordNowAsync(AuditActions.CandidatesExported, "candidate", null,
            new { rows = rows.Count, total, truncated = total > rows.Count, query = !string.IsNullOrWhiteSpace(req.Q), filters = FilterKeys(req.Filters), sort = req.Sort }, ct: ct);

        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers["X-Export-Rows"] = rows.Count.ToString(CultureInfo.InvariantCulture);
        http.Response.Headers["X-Export-Total"] = total.ToString(CultureInfo.InvariantCulture);
        var name = $"candidates-{clock.UtcNow:yyyyMMdd-HHmm}.csv";
        return TypedResults.File(Csv.Document(Columns, rows), "text/csv; charset=utf-8", name);
    }

    /// <summary>Which filters were used (names only, never values): enough to spot an export spread over many slices.</summary>
    private static List<string> FilterKeys(SearchFilters? f)
    {
        if (f is null) return [];
        var json = System.Text.Json.JsonSerializer.SerializeToNode(f, Json)!.AsObject();
        return [.. json.Where(kv => kv.Value is not null && !(kv.Value is System.Text.Json.Nodes.JsonArray { Count: 0 })).Select(kv => kv.Key).Order(StringComparer.Ordinal)];
    }
}
