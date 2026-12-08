using System.Text.Json;
using BuildingEngine.Platform.Jobs;

namespace BuildingEngine.Platform.Plans;

/// <summary>A plan as the editor sees it: the job's state and, once done, the walls in the wall-candidates v1 contract.</summary>
public sealed record PlanResponse(
    Guid Id,
    string Status,
    Guid DocumentId,
    string FileName,
    int Page,
    string Scale,
    double MetersPerPoint,
    int Attempts,
    string? Error,
    JsonElement? Walls,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static PlanResponse From(PlanJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return new PlanResponse(job.Id, job.Status.ToString().ToLowerInvariant(), job.DocumentId, job.FileName, job.Page, new Scale(job.ScaleDenominator).ToString(),
            job.MetersPerPoint, job.Attempts, job.Error, job.Walls, job.CreatedAt, job.UpdatedAt);
    }
}
