using Microsoft.EntityFrameworkCore;
using TalentReservoir.Domain.Files;
using NpgsqlTypes;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Search;

/// <summary>"phrase" (default): words in this order, stemmed (english tsvector). "contains": a literal substring (pg_trgm).</summary>
public sealed record TextSearchRequest(string Text, string? Mode = null, int Page = 1, int PageSize = 25);

public sealed record TextHit(Guid CandidateId, string Code, string? FullName, string? Headline, List<TextSegment> Snippet);

public sealed record TextSearchResult(List<TextHit> Hits, bool HasMore, int Page, int PageSize);

/// <summary>The search ran past its time limit: the words are too common to search the whole reservoir for.</summary>
public sealed class TextSearchTooBroadException(Exception inner) : Exception("The search took too long.", inner);

/// <summary>
/// Deep text search in CV text (doc 05 §5): Postgres, slower than Meili and acceptable at &lt; 500 ms. Tenant-filtered like
/// every query (rule 14); a HiringManager sees only applicants to their jobs. Results are candidates, newest first per rank.
/// </summary>
public sealed class TextSearch(AppDbContext db)
{
    public const string SearchVectorColumn = "search_vector";
    public const string SearchVectorProperty = "SearchVector";
    public const int MaxTextChars = 100_000; // indexed prefix of a CV's text (tsvector has a 1 MB limit)
    public const int MinContainsLength = 4;
    public const int MinPhraseLength = 3;

    /// <summary>Each database command of one search may run this long (review M3: Postgres also carries the queue and sessions).</summary>
    public static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(3);
    public const int MaxLength = 200;
    public const int MaxPageSize = 50;
    private const string Pre = "";
    private const string Post = "";
    /// <summary>ts_headline marks matches with the same private-use markers as Meili highlights (<see cref="CandidateSearch.Segments"/>).</summary>
    private const string HeadlineOptions = "StartSel=, StopSel=, MaxWords=30, MinWords=12, MaxFragments=2, FragmentDelimiter=\" … \"";

    public async Task<TextSearchResult> SearchAsync(SearchViewer viewer, TextSearchRequest request, CancellationToken ct)
    {
        var previous = db.Database.GetCommandTimeout();
        db.Database.SetCommandTimeout(CommandTimeout);
        try
        {
            return await RunAsync(viewer, request, ct);
        }
        catch (Exception e) when (!ct.IsCancellationRequested && (e is TimeoutException || e.InnerException is TimeoutException
            || (e is Npgsql.PostgresException { SqlState: "57014" }) || e.InnerException is Npgsql.PostgresException { SqlState: "57014" }))
        {
            throw new TextSearchTooBroadException(e);
        }
        finally
        {
            db.Database.SetCommandTimeout(previous);
        }
    }

    private async Task<TextSearchResult> RunAsync(SearchViewer viewer, TextSearchRequest request, CancellationToken ct)
    {
        var text = request.Text.Trim();
        var contains = string.Equals(request.Mode, "contains", StringComparison.Ordinal);
        var candidates = db.Candidates.AsNoTracking().Where(c => c.MergedIntoId == null);
        if (!viewer.SeesAll)
        {
            var scope = await db.UserJobAccess.AsNoTracking().Where(a => a.UserId == viewer.UserId).Select(a => a.JobId).ToListAsync(ct);
            if (scope.Count == 0) return new TextSearchResult([], false, request.Page, request.PageSize);
            candidates = candidates.Where(c => db.Applications.Any(a => a.CandidateId == c.Id && a.JobId != null && scope.Contains(a.JobId.Value)));
        }
        var skip = (request.Page - 1) * request.PageSize;
        var take = request.PageSize + 1;

        List<(Guid Id, string Code, string? FullName, string? Headline)> page;
        if (contains)
        {
            var pattern = "%" + Like(text) + "%";
            var docs = db.CvDocuments.AsNoTracking().Where(d => d.CandidateId != null && d.DocType != DocumentType.Business && EF.Functions.ILike(d.TextContent, pattern, "\\"));
            page = (await candidates.Where(c => docs.Any(d => d.CandidateId == c.Id))
                    .OrderByDescending(c => c.LastSeenAt).ThenBy(c => c.Id).Skip(skip).Take(take)
                    .Select(c => new { c.Id, c.Code, c.FullName, c.Headline }).ToListAsync(ct))
                .Select(c => (c.Id, c.Code, (string?)c.FullName, (string?)c.Headline)).ToList();
        }
        else
        {
            var ranked = from d in db.CvDocuments.AsNoTracking()
                         where d.CandidateId != null && d.DocType != DocumentType.Business && EF.Property<NpgsqlTsVector>(d, SearchVectorProperty).Matches(EF.Functions.PhraseToTsQuery("english", text))
                         group d by d.CandidateId into g
                         select new { CandidateId = g.Key!.Value, Rank = g.Max(d => EF.Property<NpgsqlTsVector>(d, SearchVectorProperty).Rank(EF.Functions.PhraseToTsQuery("english", text))) };
            page = (await (from r in ranked
                           join c in candidates on r.CandidateId equals c.Id
                           orderby r.Rank descending, c.LastSeenAt descending, c.Id
                           select new { c.Id, c.Code, c.FullName, c.Headline }).Skip(skip).Take(take).ToListAsync(ct))
                .Select(c => (c.Id, c.Code, (string?)c.FullName, (string?)c.Headline)).ToList();
        }

        var more = page.Count > request.PageSize;
        if (more) page.RemoveAt(page.Count - 1);
        var ids = page.Select(p => p.Id).ToList();
        var snippets = new Dictionary<Guid, List<TextSegment>>();
        if (ids.Count > 0)
        {
            if (contains)
            {
                var pattern = "%" + Like(text) + "%";
                var rows = await db.CvDocuments.AsNoTracking()
                    .Where(d => d.CandidateId != null && d.DocType != DocumentType.Business && ids.Contains(d.CandidateId.Value) && EF.Functions.ILike(d.TextContent, pattern, "\\"))
                    .Select(d => new { CandidateId = d.CandidateId!.Value, Text = d.TextContent.Substring(0, MaxTextChars) }).ToListAsync(ct);
                foreach (var row in rows) snippets.TryAdd(row.CandidateId, Around(CandidateSearch.WithoutMarkers(row.Text), text));
            }
            else
            {
                var rows = await db.CvDocuments.AsNoTracking()
                    .Where(d => d.CandidateId != null && d.DocType != DocumentType.Business && ids.Contains(d.CandidateId.Value)
                        && EF.Property<NpgsqlTsVector>(d, SearchVectorProperty).Matches(EF.Functions.PhraseToTsQuery("english", text)))
                    .Select(d => new
                    {
                        CandidateId = d.CandidateId!.Value,
                        // Markers in the CV text itself are removed first, so only ts_headline's own mark matches (review L3).
                        Snippet = EF.Functions.PhraseToTsQuery("english", text).GetResultHeadline("english",
                            d.TextContent.Substring(0, MaxTextChars).Replace("\uE000", "").Replace("\uE001", ""), HeadlineOptions),
                    }).ToListAsync(ct);
                foreach (var row in rows) snippets.TryAdd(row.CandidateId, CandidateSearch.Segments(Squash(row.Snippet)));
            }
        }
        var hits = page.Select(p => new TextHit(p.Id, p.Code, p.FullName, p.Headline, snippets.GetValueOrDefault(p.Id) ?? [])).ToList();
        return new TextSearchResult(hits, more, request.Page, request.PageSize);
    }

    /// <summary>About 160 characters around the first case-insensitive occurrence, with the occurrence marked.</summary>
    public static List<TextSegment> Around(string text, string needle)
    {
        var at = text.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
        if (at < 0) return [];
        var start = Math.Max(0, at - 80);
        var end = Math.Min(text.Length, at + needle.Length + 80);
        var segments = new List<TextSegment>();
        if (at > start) segments.Add(new TextSegment((start > 0 ? "… " : "") + Squash(text[start..at]).TrimStart(), false));
        segments.Add(new TextSegment(text.Substring(at, needle.Length), true));
        if (end > at + needle.Length) segments.Add(new TextSegment(Squash(text[(at + needle.Length)..end]).TrimEnd() + (end < text.Length ? " …" : ""), false));
        return segments;
    }

    private static string Squash(string s) =>
        System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ", System.Text.RegularExpressions.RegexOptions.None, TimeSpan.FromSeconds(1));

    public static string Like(string value) => value.Replace("\\", "\\\\", StringComparison.Ordinal)
        .Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);
}
