using FluentValidation;
using TalentReservoir.Api.Security;
using TalentReservoir.Application.Abstractions;
using TalentReservoir.Domain.Backlog;
using TalentReservoir.Infrastructure.Backlog;
using static TalentReservoir.Api.Endpoints.EndpointHelpers;

namespace TalentReservoir.Api.Endpoints;

/// <summary>
/// Admin → Backlog (doc 03 §7, ADR 0015): the estimate and progress of the historical import, starting and pausing
/// it, subject clusters, mapping a cluster to a job, and queuing AI attribution for the rest. Admin only.
/// </summary>
public static class BacklogEndpoints
{
    public static IEndpointRouteBuilder MapBacklogEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/admin/backlog").WithTags("Backlog").RequireAuthorization(Policies.Admin).WithMetadata(new BodySizeLimit(64 * 1024));
        g.MapGet("", async (BacklogService s, CancellationToken ct) => TypedResults.Ok(await s.OverviewAsync(ct)))
            .Produces<BacklogOverview>().WithName("GetBacklog");
        g.MapPost("/start", StartAsync).WithName("StartBacklog");
        g.MapPost("/pause", PauseAsync).WithName("PauseBacklog");
        g.MapGet("/clusters", async (BacklogService s, CancellationToken ct) => TypedResults.Ok(await s.ClustersAsync(ct)))
            .Produces<List<ClusterRow>>().WithName("ListBacklogClusters");
        g.MapPost("/map", MapAsync).Validate<MapRequest>().Produces<MapResult>().WithName("MapBacklogCluster");
        g.MapPost("/attribute", async (BacklogService s, CancellationToken ct) => TypedResults.Ok(new AttributionQueued(await s.RequestAttributionAsync(ct))))
            .Produces<AttributionQueued>().WithName("RequestBacklogAttribution");
        return app;
    }

    public sealed record MapRequest(List<string> Keys, Guid JobId);

    public sealed record AttributionQueued(int Applications);

    private static async Task<IResult> StartAsync(BacklogService s, ICurrentRequest current, CancellationToken ct)
    {
        await s.StartAsync(current.UserId!.Value, ct);
        return TypedResults.NoContent();
    }

    private static async Task<IResult> PauseAsync(BacklogService s, CancellationToken ct) =>
        await s.PauseAsync(ct) == BacklogError.None ? TypedResults.NoContent()
            : Problem(StatusCodes.Status409Conflict, "not_running", "The backlog import is not running.");

    private static async Task<IResult> MapAsync(MapRequest req, BacklogService s, CancellationToken ct)
    {
        var (error, result) = await s.MapAsync(req.Keys, req.JobId, ct);
        return error switch
        {
            BacklogError.None => TypedResults.Ok(result),
            BacklogError.Conflict => Problem(StatusCodes.Status409Conflict, "job_not_mappable", "Choose an open, closed or legacy job, and at least one subject."),
            _ => TypedResults.NotFound(),
        };
    }

    public sealed class MapRequestValidator : AbstractValidator<MapRequest>
    {
        public MapRequestValidator()
        {
            RuleFor(x => x.JobId).NotEmpty();
            RuleFor(x => x.Keys).NotNull().Must(k => k.Count is > 0 and <= BacklogService.MaxMapKeys)
                .WithMessage($"Choose between 1 and {BacklogService.MaxMapKeys} subjects.");
            RuleForEach(x => x.Keys).NotEmpty().MaximumLength(SubjectKey.MaxLength);
        }
    }
}
