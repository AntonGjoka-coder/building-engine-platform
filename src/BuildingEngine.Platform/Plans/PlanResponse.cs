using System.Text.Json;
using BuildingEngine.Platform.Jobs;

namespace BuildingEngine.Platform.Plans;

/// <summary>
/// A plan as the editor sees it: the job's state, the scale it measures with and where that came from (given, page or
/// architect), and each step's answer as soon as it has one: scaleReading (scale-resolution v1), walls
/// (wall-candidates v1), openings (opening-candidates v1), rooms (room-candidates v1), roomTypes (room-types v1),
/// fixtures (fixture-candidates v1), heights (plan-heights v1) and model (building-model v1). The builder's materials
/// come with them: <c>build</c> on a wall, <c>material</c> on an opening, and roomBuilds for floors and ceilings.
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
    JsonElement? RoomTypes,
    JsonElement? Fixtures,
    JsonElement? Heights,
    JsonElement? Model,
    JsonElement? RoomBuilds,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static PlanResponse From(PlanJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return new PlanResponse(job.Id, PlanJobStore.StatusName(job.Status), job.DocumentId, job.FileName, job.Page,
            job.ScaleDenominator is { } n ? new Scale(n).ToString() : null, job.MetersPerPoint, job.ScaleSource, job.Attempts, job.Error, job.ScaleReading, job.Walls, job.Openings, job.Rooms, job.RoomTypes, job.Fixtures, job.Heights, job.Model, Build.ByRoom(job.RoomBuilds, job.Rooms), job.CreatedAt, job.UpdatedAt);
    }
}

/// <summary>A plan in the list: no step answers.</summary>
public sealed record PlanSummary(Guid Id, string Status, string FileName, int Page, string? Scale, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt)
{
    public static PlanSummary From(PlanJob job)
    {
        ArgumentNullException.ThrowIfNull(job);
        return new PlanSummary(job.Id, PlanJobStore.StatusName(job.Status), job.FileName, job.Page, job.ScaleDenominator is { } n ? new Scale(n).ToString() : null, job.CreatedAt, job.UpdatedAt);
    }
}
