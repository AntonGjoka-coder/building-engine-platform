using System.Text.Json;
using BuildingEngine.Platform.Jobs;

namespace BuildingEngine.Platform.Plans;

/// <summary>
/// A plan as the editor sees it: the job's state, the scale it measures with and where that came from (given, page or
/// architect), and each step's answer as soon as it has one: scaleReading (scale-resolution v1), walls
/// (wall-candidates v1), openings (opening-candidates v1) and rooms (room-candidates v1).
/// </summary>
public sealed record PlanResponse(
    Guid Id,
    string Status,
    Guid DocumentId,
    string FileName,
    int Page,
    string? Scale,
    double? MetersPerPoint,
    string? ScaleSource,
    int Attempts,
    string? Error,
    JsonElement? ScaleReading,
    JsonElement? Walls,
    JsonElement? Openings,
    JsonElement? Rooms,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static PlanResponse From(PlanJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return new PlanResponse(job.Id, PlanJobStore.StatusName(job.Status), job.DocumentId, job.FileName, job.Page,
            job.ScaleDenominator is { } n ? new Scale(n).ToString() : null, job.MetersPerPoint, job.ScaleSource, job.Attempts, job.Error, job.ScaleReading, job.Walls, job.Openings, job.Rooms, job.CreatedAt, job.UpdatedAt);
    }
}
