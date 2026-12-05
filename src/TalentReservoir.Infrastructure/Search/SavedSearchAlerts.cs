using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Domain.Search;
using TalentReservoir.Domain.Security;
using TalentReservoir.Infrastructure.Configuration;
using TalentReservoir.Infrastructure.Messaging;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Infrastructure.Search;

/// <summary>
/// Saved-search alerts (ADR 0020). Counting is shared by the API (the in-app "new" count) and the Worker (the
/// daily digest); both search as the owner, so a HiringManager's counts stay within their jobs.
/// </summary>
public sealed class SavedSearchCounter(CandidateSearch search)
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static SearchRequest Parse(string queryJson) => JsonSerializer.Deserialize<SearchRequest>(queryJson, Json) ?? new SearchRequest();

    /// <summary>As <c>SearchEndpoints.Viewer</c>: any Admin or Recruiter role sees the whole reservoir.</summary>
    public static bool SeesAll(IEnumerable<string?> roles) => roles.Any(r => r is Roles.Admin or Roles.Recruiter);

    /// <summary>How many candidates matching the saved query were received at or after <paramref name="since"/>.</summary>
    public async Task<int> CountSinceAsync(SearchViewer viewer, string queryJson, DateTimeOffset since, CancellationToken ct)
    {
        var request = Parse(queryJson) with { Page = 1, PageSize = 1, Facets = null };
        var result = await search.SearchAsync(viewer, request, ct, receivedSince: since);
        return result.Total;
    }
}

/// <summary>
/// One org's digest pass (under its tenant). For each active user whose local time is past
/// <see cref="SavedSearch.DigestFrom"/> and who has alerting searches not yet done today: count what arrived since
/// each search's watermark, queue one email when anything is new, and move the watermarks, in one transaction per
/// user (a re-run sends nothing twice). A search error leaves that user for the next pass.
/// </summary>
public sealed partial class SavedSearchDigest(
    AppDbContext db, ITenantContext tenant, SavedSearchCounter counter, EmailOutbox outbox, TalentReservoirSettings settings, IClock clock,
    ILogger<SavedSearchDigest> logger)
{
    /// <returns>The number of digests queued.</returns>
    public async Task<int> RunAsync(CancellationToken ct)
    {
        var orgId = tenant.OrgId;
        var org = await db.Organizations.AsNoTracking().SingleAsync(o => o.Id == orgId, ct);
        var orgSettings = OrgSettings.FromJson(org.SettingsJson);
        var orgName = orgSettings.Branding.DisplayName is { Length: > 0 } dn ? dn : org.Name;

        var owners = await db.SavedSearches.AsNoTracking().Where(s => s.AlertEnabled).Select(s => s.UserId).Distinct().ToListAsync(ct);
        if (owners.Count == 0) return 0;
        var users = await db.Users.AsNoTracking().Where(u => u.OrgId == orgId && u.IsActive && owners.Contains(u.Id))
            .Select(u => new { u.Id, u.Email, u.TimeZone }).ToListAsync(ct);
        var userIds = users.Select(u => u.Id).ToList();
        var roles = (await (from ur in db.UserRoles
                            join r in db.Roles on ur.RoleId equals r.Id
                            where userIds.Contains(ur.UserId)
                            select new { ur.UserId, r.Name }).ToListAsync(ct))
            .ToLookup(x => x.UserId, x => x.Name);

        var sent = 0;
        foreach (var user in users)
        {
            var now = clock.UtcNow;
            var local = LocalNow(user.TimeZone ?? orgSettings.DefaultTimeZone, now);
            if (TimeOnly.FromDateTime(local) < SavedSearch.DigestFrom) continue;
            var today = DateOnly.FromDateTime(local);
            try
            {
                if (await DigestUserAsync(user.Id, user.Email, SavedSearchCounter.SeesAll(roles[user.Id]), today, now, orgName, ct)) sent++;
            }
            catch (Exception e) when (e is MeiliException or JsonException or DbUpdateException)
            {
                // One user's failure (search down, a stored query that no longer reads, or another pass that got there
                // first) never blocks the others (review C-L1); nothing of theirs was saved.
                db.ChangeTracker.Clear();
                Log.UserFailed(logger, user.Id, e.GetType().Name);
            }
        }
        return sent;
    }

    private async Task<bool> DigestUserAsync(Guid userId, string? email, bool seesAll, DateOnly today, DateTimeOffset now, string orgName, CancellationToken ct)
    {
        var due = await db.SavedSearches.Where(s => s.UserId == userId && s.AlertEnabled && (s.AlertSentOn == null || s.AlertSentOn < today))
            .OrderBy(s => s.Name).ToListAsync(ct);
        if (due.Count == 0) return false;

        var viewer = new SearchViewer(userId, seesAll);
        var watermark = now - SavedSearch.IndexLagAllowance;
        var lines = new List<(string Name, int Count, string Link)>();
        foreach (var s in due)
        {
            var since = s.AlertSince ?? s.CreatedAt;
            var count = since < watermark ? await counter.CountSinceAsync(viewer, s.QueryJson, since, ct) : 0;
            if (count > 0) lines.Add((s.Name, count, OpenLink(s.Id)));
            s.AlertSentOn = today;
            if (since < watermark) s.AlertSince = watermark;
        }

        var queued = false;
        if (lines.Count > 0 && email is not null && EmailAddressRules.IsValid(email))
        {
            outbox.Enqueue(tenant.OrgId, email, EmailTemplates.SavedSearchDigest(orgName, lines, new Uri(settings.PublicUrl, "candidates").ToString()));
            queued = true;
        }
        await db.SaveChangesAsync(ct); // the email and the moved watermarks commit together
        if (queued) Log.Queued(logger, userId, lines.Count);
        return queued;
    }

    private string OpenLink(Guid id) => new Uri(settings.PublicUrl, $"candidates?saved={id}").ToString();

    public static DateTime LocalNow(string timeZone, DateTimeOffset utcNow) =>
        TimeZoneInfo.ConvertTime(utcNow, TimeZoneInfo.TryFindSystemTimeZoneById(timeZone, out var tz) ? tz : TimeZoneInfo.Utc).DateTime;

    private static partial class Log
    {
        [LoggerMessage(Level = LogLevel.Information, Message = "Saved-search digest queued for user {UserId} ({Searches} searches with new candidates).")]
        public static partial void Queued(ILogger logger, Guid userId, int searches);

        [LoggerMessage(Level = LogLevel.Warning, Message = "Saved-search digest for user {UserId} failed ({Error}); retrying on the next pass.")]
        public static partial void UserFailed(ILogger logger, Guid userId, string error);
    }
}
