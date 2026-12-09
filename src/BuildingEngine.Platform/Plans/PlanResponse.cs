using System.Text.Json;
using BuildingEngine.Platform.Jobs;

namespace BuildingEngine.Platform.Plans;

/// <summary>
/// A plan as the editor sees it: the job's state and each step's answer as soon as it has one: walls (wall-candidates v1),
/// openings (opening-candidates v1) and rooms (room-candidates v1).
/// </summary>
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
    JsonElement? Openings,
    JsonElement? Rooms,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static PlanResponse From(PlanJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return new PlanResponse(job.Id, job.Status.ToString().ToLowerInvariant(), job.DocumentId, job.FileName, job.Page, new Scale(job.ScaleDenominator).ToString(),
            job.MetersPerPoint, job.Attempts, job.Error, job.Walls, job.Openings, job.Rooms, job.CreatedAt, job.UpdatedAt);
    }
}
