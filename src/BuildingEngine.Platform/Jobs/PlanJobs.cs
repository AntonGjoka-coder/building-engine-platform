using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace BuildingEngine.Platform.Jobs;

public enum PlanJobStatus
{
    Queued,
    Running,
    Succeeded,
    Failed,
}

public sealed class JobOptions
{
    /// <summary>Run the worker in this process. Several platform processes may run it: jobs are claimed with row locks.</summary>
    public bool RunWorker { get; set; } = true;

    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>How long a claimed job is reserved before another worker may take it over (the first one died).</summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromMinutes(5);

    public int MaxAttempts { get; set; } = 3;

    /// <summary>Delay before the first retry; doubles with each attempt.</summary>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(10);
}

/// <summary>Reading the walls of one page of an uploaded plan.</summary>
public sealed record PlanJob(
    Guid Id,
    PlanJobStatus Status,
    Guid DocumentId,
    string FileName,
    int Page,
    int ScaleDenominator,
    double MetersPerPoint,
    int Attempts,
    string? Error,
    JsonElement? Walls,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

/// <summary>
/// The platform's job queue, a table in its own PostgreSQL database. Workers claim the oldest due job with
/// <c>FOR UPDATE SKIP LOCKED</c> and hold it for a lease; a job whose lease ran out (its worker died) is claimed again.
/// </summary>
public sealed class PlanJobStore(NpgsqlDataSource db, JobOptions options)
{
    public const string Schema = """
        CREATE TABLE IF NOT EXISTS plan_jobs (
            id                uuid PRIMARY KEY,
            status            text NOT NULL CHECK (status IN ('queued', 'running', 'succeeded', 'failed')),
            document_id       uuid NOT NULL,
            file_name         text NOT NULL,
            page              integer NOT NULL CHECK (page >= 1),
            scale_denominator integer NOT NULL CHECK (scale_denominator >= 1),
            meters_per_point  double precision NOT NULL,
            attempts          integer NOT NULL DEFAULT 0,
            run_after         timestamptz NOT NULL DEFAULT now(),
            lease_until       timestamptz,
            error             text,
            walls             jsonb,
            created_at        timestamptz NOT NULL DEFAULT now(),
            updated_at        timestamptz NOT NULL DEFAULT now()
        );
        CREATE INDEX IF NOT EXISTS plan_jobs_due ON plan_jobs (run_after) WHERE status IN ('queued', 'running');
        """;

    private const string Columns = "id, status, document_id, file_name, page, scale_denominator, meters_per_point, attempts, error, walls, created_at, updated_at";

    public async Task MigrateAsync(CancellationToken ct)
    {
        await using var command = db.CreateCommand(Schema);
        await command.ExecuteNonQueryAsync(ct);
    }

    public async Task<PlanJob> EnqueueAsync(Guid documentId, string fileName, int page, int scaleDenominator, double metersPerPoint, CancellationToken ct)
    {
        await using var command = db.CreateCommand($"""
            INSERT INTO plan_jobs (id, status, document_id, file_name, page, scale_denominator, meters_per_point)
            VALUES ($1, 'queued', $2, $3, $4, $5, $6)
            RETURNING {Columns}
            """);
        command.Parameters.Add(new() { Value = Guid.CreateVersion7() });
        command.Parameters.Add(new() { Value = documentId });
        command.Parameters.Add(new() { Value = fileName });
        command.Parameters.Add(new() { Value = page });
        command.Parameters.Add(new() { Value = scaleDenominator });
        command.Parameters.Add(new() { Value = metersPerPoint });
        return (await ReadAsync(command, ct))!;
    }

    public async Task<PlanJob?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var command = db.CreateCommand($"SELECT {Columns} FROM plan_jobs WHERE id = $1");
        command.Parameters.Add(new() { Value = id });
        return await ReadAsync(command, ct);
    }

    /// <summary>Takes the oldest due job (queued, or running with an expired lease) and counts the attempt.</summary>
    public async Task<PlanJob?> ClaimAsync(CancellationToken ct)
    {
        await using var command = db.CreateCommand($"""
            UPDATE plan_jobs SET status = 'running', attempts = attempts + 1, lease_until = now() + $1, updated_at = now()
            WHERE id = (
                SELECT id FROM plan_jobs
                WHERE (status = 'queued' AND run_after <= now()) OR (status = 'running' AND lease_until < now())
                ORDER BY run_after
                LIMIT 1
                FOR UPDATE SKIP LOCKED)
            RETURNING {Columns}
            """);
        command.Parameters.Add(new() { Value = options.Lease, NpgsqlDbType = NpgsqlDbType.Interval });
        return await ReadAsync(command, ct);
    }

    public async Task SucceedAsync(Guid id, JsonElement walls, CancellationToken ct)
    {
        await using var command = db.CreateCommand("""
            UPDATE plan_jobs SET status = 'succeeded', walls = $2, error = NULL, lease_until = NULL, updated_at = now() WHERE id = $1
            """);
        command.Parameters.Add(new() { Value = id });
        command.Parameters.Add(new() { Value = walls.GetRawText(), NpgsqlDbType = NpgsqlDbType.Jsonb });
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// Records a failed attempt. A temporary failure is retried after a delay that doubles each time, until
    /// <see cref="JobOptions.MaxAttempts"/>; a permanent one (the step refused the input) fails the job at once.
    /// </summary>
    public async Task FailAsync(PlanJob job, string error, bool permanent, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        var final = permanent || job.Attempts >= options.MaxAttempts;
        var delay = options.RetryDelay * Math.Pow(2, Math.Max(0, job.Attempts - 1));
        await using var command = db.CreateCommand("""
            UPDATE plan_jobs
            SET status = CASE WHEN $3 THEN 'failed' ELSE 'queued' END,
                run_after = now() + $4, lease_until = NULL, error = $2, updated_at = now()
            WHERE id = $1
            """);
        command.Parameters.Add(new() { Value = job.Id });
        command.Parameters.Add(new() { Value = error });
        command.Parameters.Add(new() { Value = final });
        command.Parameters.Add(new() { Value = delay, NpgsqlDbType = NpgsqlDbType.Interval });
        await command.ExecuteNonQueryAsync(ct);
    }

    private static async Task<PlanJob?> ReadAsync(NpgsqlCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        JsonElement? walls = null;
        if (!await reader.IsDBNullAsync(9, ct))
        {
            using var doc = JsonDocument.Parse(reader.GetString(9));
            walls = doc.RootElement.Clone();
        }

        return new PlanJob(
            reader.GetGuid(0),
            Enum.Parse<PlanJobStatus>(reader.GetString(1), ignoreCase: true),
            reader.GetGuid(2),
            reader.GetString(3),
            reader.GetInt32(4),
            reader.GetInt32(5),
            reader.GetDouble(6),
            reader.GetInt32(7),
            await reader.IsDBNullAsync(8, ct) ? null : reader.GetString(8),
            walls,
            reader.GetFieldValue<DateTimeOffset>(10),
            reader.GetFieldValue<DateTimeOffset>(11));
    }
}
