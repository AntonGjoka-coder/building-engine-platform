using Npgsql;
using NpgsqlTypes;

namespace BuildingEngine.Platform.Jobs;

/// <summary>A fixture type the architect gave a drawing (by its signature) or a code, or "none" for one that is not a fixture.</summary>
public sealed record FixtureLesson(string? Signature, string? Code, string Type, Guid? PlanId, DateTimeOffset CreatedAt);

/// <summary>
/// The Fixtures step's memory: every correction the architect made to a detected fixture's type, and every detected
/// fixture they deleted, under the drawing's signature (or the code that named it). Sent with every Fixtures request,
/// oldest first, so the latest lesson for a drawing or code wins.
/// </summary>
public sealed class FixtureLessonStore(NpgsqlDataSource db)
{
    public async Task AddAsync(IEnumerable<(string? Signature, string? Code, string Type)> lessons, Guid planId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(lessons);
        await using var batch = db.CreateBatch();
        foreach (var (signature, code, type) in lessons)
        {
            var command = new NpgsqlBatchCommand("INSERT INTO fixture_lessons (id, signature, code, type, plan_id, created_at) VALUES ($1, $2, $3, $4, $5, clock_timestamp())");
            command.Parameters.Add(new() { Value = Guid.CreateVersion7() });
            command.Parameters.Add(new() { Value = (object?)signature ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
            command.Parameters.Add(new() { Value = (object?)code?.Trim() ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text });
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
    public async Task<IReadOnlyList<FixtureLesson>> ListAsync(CancellationToken ct)
    {
        await using var command = db.CreateCommand("SELECT signature, code, type, plan_id, created_at FROM fixture_lessons ORDER BY created_at, id");
        await using var reader = await command.ExecuteReaderAsync(ct);
        var lessons = new List<FixtureLesson>();
        while (await reader.ReadAsync(ct))
        {
            lessons.Add(new FixtureLesson(
                await reader.IsDBNullAsync(0, ct) ? null : reader.GetString(0),
                await reader.IsDBNullAsync(1, ct) ? null : reader.GetString(1),
                reader.GetString(2),
                await reader.IsDBNullAsync(3, ct) ? null : reader.GetGuid(3),
                reader.GetFieldValue<DateTimeOffset>(4)));
        }

        return lessons;
    }
}
