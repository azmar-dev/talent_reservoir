using Microsoft.EntityFrameworkCore;
using TalentReservoir.Domain.Organizations;
using TalentReservoir.Infrastructure.Persistence;

namespace TalentReservoir.Api.Endpoints;

internal static class EndpointHelpers
{
    /// <summary>The name shown to people (branding display name, else the org's name).</summary>
    public static async Task<string> OrgDisplayNameAsync(AppDbContext db, Guid orgId, CancellationToken ct)
    {
        var org = await db.Organizations.AsNoTracking().SingleAsync(o => o.Id == orgId, ct);
        var name = OrgSettings.FromJson(org.SettingsJson).Branding.DisplayName;
        return string.IsNullOrWhiteSpace(name) ? org.Name : name;
    }

    public static IResult Problem(int status, string code, string detail) =>
        TypedResults.Problem(statusCode: status, title: code, detail: detail, extensions: new Dictionary<string, object?> { ["code"] = code });

    public static IResult Invalid(string field, string message) =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });

    public static IResult Invalid(Microsoft.AspNetCore.Identity.IdentityResult result, string field) =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = result.Errors.Select(e => e.Description).ToArray() });
}
