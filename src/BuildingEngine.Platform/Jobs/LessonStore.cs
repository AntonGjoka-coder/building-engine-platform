using Npgsql;

namespace BuildingEngine.Platform.Jobs;

/// <summary>A room type the architect gave a room, remembered under one of the room's labels.</summary>
public sealed record RoomTypeLesson(string Label, string Type, Guid? PlanId, DateTimeOffset CreatedAt);

/// <summary>
/// The room-type step's memory: every type the architect gave a room, under each label written in it. Sent with every
/// RoomTypes request, oldest first, so a later lesson for the same words wins. Kept here because the step services
/// store nothing (docs/LEARNING_LOOP.md: learned dictionaries).
/// </summary>
public sealed class LessonStore(NpgsqlDataSource db)
{
    public async Task AddAsync(IEnumerable<string> labels, string type, Guid planId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(labels);
        await using var batch = db.CreateBatch();
        foreach (var label in labels.Where(l => !string.IsNullOrWhiteSpace(l)).Distinct(StringComparer.Ordinal))
        {
            var command = new NpgsqlBatchCommand("INSERT INTO room_type_lessons (id, label, type, plan_id, created_at) VALUES ($1, $2, $3, $4, clock_timestamp())");
            command.Parameters.Add(new() { Value = Guid.CreateVersion7() });
            command.Parameters.Add(new() { Value = label.Trim() });
            command.Parameters.Add(new() { Value = type });
            command.Parameters.Add(new() { Value = planId });
            batch.BatchCommands.Add(command);
        }

        if (batch.BatchCommands.Count > 0)
        {
            await batch.ExecuteNonQueryAsync(ct);
        }
    }

    /// <summary>Every lesson, oldest first.</summary>
    public async Task<IReadOnlyList<RoomTypeLesson>> ListAsync(CancellationToken ct)
    {
        await using var command = db.CreateCommand("SELECT label, type, plan_id, created_at FROM room_type_lessons ORDER BY created_at, id");
        await using var reader = await command.ExecuteReaderAsync(ct);
        var lessons = new List<RoomTypeLesson>();
        while (await reader.ReadAsync(ct))
        {
            lessons.Add(new RoomTypeLesson(reader.GetString(0), reader.GetString(1), await reader.IsDBNullAsync(2, ct) ? null : reader.GetGuid(2), reader.GetFieldValue<DateTimeOffset>(3)));
        }

        return lessons;
    }
}
