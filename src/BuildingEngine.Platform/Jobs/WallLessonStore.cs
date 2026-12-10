using Npgsql;

namespace BuildingEngine.Platform.Jobs;

/// <summary>An opening kind the architect gave a gap drawn a certain way (its signature in opening-candidates v1).</summary>
public sealed record OpeningLesson(string Signature, string Kind, Guid? PlanId, DateTimeOffset CreatedAt);

/// <summary>A CAD layer whose lines the architect showed are not walls (by deleting the walls drawn on it).</summary>
public sealed record WallLesson(string Layer, Guid? PlanId, DateTimeOffset CreatedAt);

/// <summary>
/// The Walls and Openings steps' memory, from the architect's wall and opening edits. Sent with every Walls and
/// Openings request, oldest first, so the latest lesson for a signature wins.
/// </summary>
public sealed class WallLessonStore(NpgsqlDataSource db)
{
    public async Task AddAsync(IEnumerable<(string Signature, string Kind)> openings, IEnumerable<string> notWallLayers, Guid planId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(openings);
        ArgumentNullException.ThrowIfNull(notWallLayers);
        await using var batch = db.CreateBatch();
        foreach (var (signature, kind) in openings)
        {
            var command = new NpgsqlBatchCommand("INSERT INTO opening_lessons (id, signature, kind, plan_id, created_at) VALUES ($1, $2, $3, $4, clock_timestamp())");
            command.Parameters.Add(new() { Value = Guid.CreateVersion7() });
            command.Parameters.Add(new() { Value = signature });
            command.Parameters.Add(new() { Value = kind });
            command.Parameters.Add(new() { Value = planId });
            batch.BatchCommands.Add(command);
        }

        foreach (var layer in notWallLayers)
        {
            var command = new NpgsqlBatchCommand("INSERT INTO wall_lessons (id, layer, plan_id, created_at) VALUES ($1, $2, $3, clock_timestamp())");
            command.Parameters.Add(new() { Value = Guid.CreateVersion7() });
            command.Parameters.Add(new() { Value = layer });
            command.Parameters.Add(new() { Value = planId });
            batch.BatchCommands.Add(command);
        }

        if (batch.BatchCommands.Count > 0)
        {
            await batch.ExecuteNonQueryAsync(ct);
        }
    }

    /// <summary>Every opening lesson, oldest first.</summary>
    public async Task<IReadOnlyList<OpeningLesson>> OpeningsAsync(CancellationToken ct)
    {
        await using var command = db.CreateCommand("SELECT signature, kind, plan_id, created_at FROM opening_lessons ORDER BY created_at, id");
        await using var reader = await command.ExecuteReaderAsync(ct);
        var lessons = new List<OpeningLesson>();
        while (await reader.ReadAsync(ct))
        {
            lessons.Add(new OpeningLesson(reader.GetString(0), reader.GetString(1), await reader.IsDBNullAsync(2, ct) ? null : reader.GetGuid(2), reader.GetFieldValue<DateTimeOffset>(3)));
        }

        return lessons;
    }

    /// <summary>Every wall lesson, oldest first.</summary>
    public async Task<IReadOnlyList<WallLesson>> WallsAsync(CancellationToken ct)
    {
        await using var command = db.CreateCommand("SELECT layer, plan_id, created_at FROM wall_lessons ORDER BY created_at, id");
        await using var reader = await command.ExecuteReaderAsync(ct);
        var lessons = new List<WallLesson>();
        while (await reader.ReadAsync(ct))
        {
            lessons.Add(new WallLesson(reader.GetString(0), await reader.IsDBNullAsync(1, ct) ? null : reader.GetGuid(1), reader.GetFieldValue<DateTimeOffset>(2)));
        }

        return lessons;
    }
}
