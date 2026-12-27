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

    /// <summary>The page's scale could not be read and none was given: the architect must give it (PUT .../scale).</summary>
    NeedsScale,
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

/// <summary>The analysis steps a plan job runs after Documents, in order. Each step's answer is stored as it comes.</summary>
public enum PlanStep
{
    Scale,
    Walls,
    Openings,
    Rooms,
    Heights,
    RoomTypes,
    Fixtures,
    Model,
}

/// <summary>Where the scale a job measures with came from.</summary>
public static class ScaleSource
{
    /// <summary>Given with the upload.</summary>
    public const string Given = "given";

    /// <summary>Read from the page by the Scale step.</summary>
    public const string Page = "page";

    /// <summary>Given by the architect after the upload.</summary>
    public const string Architect = "architect";
}

/// <summary>
/// Reading one page of an uploaded plan: its scale, its walls, then the openings in them, then the rooms they close.
/// The scale is null until it is given or read from the page.
/// </summary>
public sealed record PlanJob(
    Guid Id,
    PlanJobStatus Status,
    Guid DocumentId,
    string FileName,
    int Page,
    int? ScaleDenominator,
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
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    JsonElement? Kept = null,
    JsonElement? RoomBuilds = null);

/// <summary>
/// The platform's job queue, a table in its own PostgreSQL database. Workers claim the oldest due job with
/// <c>FOR UPDATE SKIP LOCKED</c> and hold it for a lease; a job whose lease ran out (its worker died) is claimed again.
/// Each step's answer is stored as soon as it comes, so a retry starts at the step that failed.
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
        ALTER TABLE plan_jobs ADD COLUMN IF NOT EXISTS openings jsonb;
        ALTER TABLE plan_jobs ADD COLUMN IF NOT EXISTS rooms jsonb;
        ALTER TABLE plan_jobs ADD COLUMN IF NOT EXISTS scale jsonb;
        ALTER TABLE plan_jobs ADD COLUMN IF NOT EXISTS scale_source text;
        ALTER TABLE plan_jobs ALTER COLUMN scale_denominator DROP NOT NULL;
        ALTER TABLE plan_jobs ALTER COLUMN meters_per_point DROP NOT NULL;
        UPDATE plan_jobs SET scale_source = 'given' WHERE scale_source IS NULL AND scale_denominator IS NOT NULL;
        ALTER TABLE plan_jobs DROP CONSTRAINT IF EXISTS plan_jobs_status_check;
        ALTER TABLE plan_jobs ADD COLUMN IF NOT EXISTS room_types jsonb;
        ALTER TABLE plan_jobs ADD COLUMN IF NOT EXISTS model jsonb;
        CREATE TABLE IF NOT EXISTS room_type_lessons (
            id         uuid PRIMARY KEY,
            label      text NOT NULL,
            type       text NOT NULL,
            plan_id    uuid,
            created_at timestamptz NOT NULL DEFAULT now()
        );
        ALTER TABLE plan_jobs ADD COLUMN IF NOT EXISTS fixtures jsonb;
        CREATE TABLE IF NOT EXISTS fixture_lessons (
            id         uuid PRIMARY KEY,
            signature  text,
            code       text,
            type       text NOT NULL,
            plan_id    uuid,
            created_at timestamptz NOT NULL DEFAULT now(),
            CHECK ((signature IS NULL) <> (code IS NULL))
        );
        ALTER TABLE plan_jobs ADD COLUMN IF NOT EXISTS heights jsonb;
        CREATE TABLE IF NOT EXISTS opening_lessons (
            id         uuid PRIMARY KEY,
            signature  text NOT NULL,
            kind       text NOT NULL,
            plan_id    uuid,
            created_at timestamptz NOT NULL DEFAULT now()
        );
        CREATE TABLE IF NOT EXISTS wall_lessons (
            id         uuid PRIMARY KEY,
            layer      text NOT NULL,
            plan_id    uuid,
            created_at timestamptz NOT NULL DEFAULT now()
        );
        ALTER TABLE plan_jobs ADD COLUMN IF NOT EXISTS kept jsonb;
        ALTER TABLE plan_jobs ADD COLUMN IF NOT EXISTS room_builds jsonb;
        ALTER TABLE plan_jobs ADD COLUMN IF NOT EXISTS symbols jsonb;
        ALTER TABLE plan_jobs ADD CONSTRAINT plan_jobs_status_check CHECK (status IN ('queued', 'running', 'succeeded', 'failed', 'needs_scale'));
        """;

    private const string Columns = "id, status, document_id, file_name, page, scale_denominator, meters_per_point, scale_source, attempts, error, scale, walls, openings, rooms, room_types, fixtures, heights, model, created_at, updated_at, kept, room_builds";

    public async Task MigrateAsync(CancellationToken ct)
    {
        await using var command = db.CreateCommand(Schema);
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Queues a page. With no scale, the Scale step reads it from the page.</summary>
    /// <param name="symbols">What the codes on this plan stand for, fixture type by code, for this plan alone.</param>
    public async Task<PlanJob> EnqueueAsync(Guid documentId, string fileName, int page, int? scaleDenominator, double? metersPerPoint, CancellationToken ct, IReadOnlyDictionary<string, string>? symbols = null)
    {
        await using var command = db.CreateCommand($"""
            INSERT INTO plan_jobs (id, status, document_id, file_name, page, scale_denominator, meters_per_point, scale_source, symbols)
            VALUES ($1, 'queued', $2, $3, $4, $5, $6, CASE WHEN $5 IS NULL THEN NULL ELSE 'given' END, $7)
            RETURNING {Columns}
            """);
        command.Parameters.Add(new() { Value = Guid.CreateVersion7() });
        command.Parameters.Add(new() { Value = documentId });
        command.Parameters.Add(new() { Value = fileName });
        command.Parameters.Add(new() { Value = page });
        command.Parameters.Add(new() { Value = (object?)scaleDenominator ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Integer });
        command.Parameters.Add(new() { Value = (object?)metersPerPoint ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Double });
        command.Parameters.Add(new() { Value = symbols is { Count: > 0 } ? JsonSerializer.Serialize(symbols) : DBNull.Value, NpgsqlDbType = NpgsqlDbType.Jsonb });
        return (await ReadAsync(command, ct))!;
    }

    /// <summary>What the uploader said the codes on the plan stand for; empty when they said nothing.</summary>
    public async Task<IReadOnlyDictionary<string, string>> SymbolsAsync(Guid id, CancellationToken ct)
    {
        await using var command = db.CreateCommand("SELECT symbols FROM plan_jobs WHERE id = $1");
        command.Parameters.Add(new() { Value = id });
        return await command.ExecuteScalarAsync(ct) is string json ? JsonSerializer.Deserialize<Dictionary<string, string>>(json)! : new Dictionary<string, string>();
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

    /// <summary>Stores one step's answer; the job keeps running.</summary>
    public async Task SaveStepAsync(Guid id, PlanStep step, JsonElement result, CancellationToken ct)
    {
        var column = step switch
        {
            PlanStep.Scale => "scale",
            PlanStep.Walls => "walls",
            PlanStep.Openings => "openings",
            PlanStep.Rooms => "rooms",
            PlanStep.RoomTypes => "room_types",
            PlanStep.Fixtures => "fixtures",
            PlanStep.Heights => "heights",
            PlanStep.Model => "model",
            _ => throw new ArgumentOutOfRangeException(nameof(step)),
        };
        await using var command = db.CreateCommand($"UPDATE plan_jobs SET {column} = $2, updated_at = now() WHERE id = $1");
        command.Parameters.Add(new() { Value = id });
        command.Parameters.Add(new() { Value = result.GetRawText(), NpgsqlDbType = NpgsqlDbType.Jsonb });
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Takes the scale the Scale step read from the page; the job keeps running.</summary>
    public async Task UsePageScaleAsync(Guid id, int denominator, double metersPerPoint, CancellationToken ct)
    {
        await using var command = db.CreateCommand("""
            UPDATE plan_jobs SET scale_denominator = $2, meters_per_point = $3, scale_source = 'page', updated_at = now()
            WHERE id = $1 AND scale_denominator IS NULL
            """);
        command.Parameters.Add(new() { Value = id });
        command.Parameters.Add(new() { Value = denominator });
        command.Parameters.Add(new() { Value = metersPerPoint });
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Stops the job until the architect gives the scale the page did not show.</summary>
    public async Task WaitForScaleAsync(Guid id, string reason, CancellationToken ct)
    {
        await using var command = db.CreateCommand("""
            UPDATE plan_jobs SET status = 'needs_scale', error = $2, lease_until = NULL, updated_at = now() WHERE id = $1
            """);
        command.Parameters.Add(new() { Value = id });
        command.Parameters.Add(new() { Value = reason });
        await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>
    /// The architect gives (or corrects) the scale. Every answer measured with the old scale is dropped and the job is
    /// queued again with fresh attempts. Refused (null) while a worker runs the job.
    /// </summary>
    public async Task<PlanJob?> SetScaleAsync(Guid id, int denominator, double metersPerPoint, CancellationToken ct)
    {
        await using var command = db.CreateCommand($"""
            UPDATE plan_jobs
            SET scale_denominator = $2, meters_per_point = $3, scale_source = 'architect', status = 'queued', attempts = 0,
                run_after = now(), lease_until = NULL, error = NULL, walls = NULL, openings = NULL, rooms = NULL, room_types = NULL, fixtures = NULL, heights = NULL, model = NULL, kept = NULL, room_builds = NULL, updated_at = now()
            WHERE id = $1 AND status <> 'running'
            RETURNING {Columns}
            """);
        command.Parameters.Add(new() { Value = id });
        command.Parameters.Add(new() { Value = denominator });
        command.Parameters.Add(new() { Value = metersPerPoint });
        return await ReadAsync(command, ct);
    }

    /// <summary>The latest plans, newest first.</summary>
    public async Task<IReadOnlyList<PlanJob>> ListAsync(int limit, CancellationToken ct)
    {
        await using var command = db.CreateCommand($"SELECT {Columns} FROM plan_jobs ORDER BY created_at DESC LIMIT $1");
        command.Parameters.Add(new() { Value = limit });
        return await ReadAllAsync(command, ct);
    }

    /// <summary>
    /// The architect's room types replace the step's answer and the model is built again from it (the other steps'
    /// answers are kept). Refused (null) while a worker runs the job or before the room types exist.
    /// </summary>
    public async Task<PlanJob?> CorrectRoomTypesAsync(Guid id, JsonElement roomTypes, CancellationToken ct)
    {
        await using var command = db.CreateCommand($"""
            UPDATE plan_jobs
            SET room_types = $2, model = NULL, status = 'queued', attempts = 0, run_after = now(), lease_until = NULL, error = NULL, updated_at = now()
            WHERE id = $1 AND status IN ('succeeded', 'failed') AND room_types IS NOT NULL
            RETURNING {Columns}
            """);
        command.Parameters.Add(new() { Value = id });
        command.Parameters.Add(new() { Value = roomTypes.GetRawText(), NpgsqlDbType = NpgsqlDbType.Jsonb });
        return await ReadAsync(command, ct);
    }

    /// <summary>
    /// The architect's fixtures (added, moved, turned, retyped, deleted) replace the step's answer and the model is built
    /// again from them. Refused (null) while a worker runs the job or before the fixtures exist.
    /// </summary>
    public async Task<PlanJob?> CorrectFixturesAsync(Guid id, JsonElement fixtures, CancellationToken ct)
    {
        await using var command = db.CreateCommand($"""
            UPDATE plan_jobs
            SET fixtures = $2, model = NULL, status = 'queued', attempts = 0, run_after = now(), lease_until = NULL, error = NULL, updated_at = now()
            WHERE id = $1 AND status IN ('succeeded', 'failed') AND fixtures IS NOT NULL
            RETURNING {Columns}
            """);
        command.Parameters.Add(new() { Value = id });
        command.Parameters.Add(new() { Value = fixtures.GetRawText(), NpgsqlDbType = NpgsqlDbType.Jsonb });
        return await ReadAsync(command, ct);
    }

    /// <summary>
    /// The architect's walls and openings replace those steps' answers. Everything read from them (rooms, heights, room
    /// types, fixtures, model) is dropped and read again; <paramref name="kept"/> is the architect's own work on the rooms
    /// and fixtures, put back as they are read (see <see cref="Plans.ArchitectWork"/>). Refused (null) while a worker runs the job or before the
    /// openings exist.
    /// </summary>
    public async Task<PlanJob?> CorrectWallsAsync(Guid id, JsonElement walls, JsonElement openings, JsonElement? kept, CancellationToken ct)
    {
        await using var command = db.CreateCommand($"""
            UPDATE plan_jobs
            SET walls = $2, openings = $3, rooms = NULL, heights = NULL, room_types = NULL, fixtures = NULL, model = NULL, kept = $4,
                status = 'queued', attempts = 0, run_after = now(), lease_until = NULL, error = NULL, updated_at = now()
            WHERE id = $1 AND status IN ('succeeded', 'failed') AND walls IS NOT NULL AND openings IS NOT NULL
            RETURNING {Columns}
            """);
        command.Parameters.Add(new() { Value = id });
        command.Parameters.Add(new() { Value = walls.GetRawText(), NpgsqlDbType = NpgsqlDbType.Jsonb });
        command.Parameters.Add(new() { Value = openings.GetRawText(), NpgsqlDbType = NpgsqlDbType.Jsonb });
        command.Parameters.Add(new() { Value = (object?)kept?.GetRawText() ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Jsonb });
        return await ReadAsync(command, ct);
    }

    /// <summary>
    /// What the builder says the floors and ceilings are made of (see <see cref="Plans.Build"/>). Nothing is read again.
    /// Refused (null) while a worker runs the job or before the rooms exist.
    /// </summary>
    public async Task<PlanJob?> SetRoomBuildsAsync(Guid id, JsonElement builds, CancellationToken ct)
    {
        await using var command = db.CreateCommand($"""
            UPDATE plan_jobs SET room_builds = $2, updated_at = now()
            WHERE id = $1 AND status IN ('succeeded', 'failed') AND rooms IS NOT NULL
            RETURNING {Columns}
            """);
        command.Parameters.Add(new() { Value = id });
        command.Parameters.Add(new() { Value = builds.GetRawText(), NpgsqlDbType = NpgsqlDbType.Jsonb });
        return await ReadAsync(command, ct);
    }

    /// <summary>Marks the job done once every step's answer is stored.</summary>
    public async Task SucceedAsync(Guid id, CancellationToken ct)
    {
        await using var command = db.CreateCommand("""
            UPDATE plan_jobs SET status = 'succeeded', error = NULL, lease_until = NULL, updated_at = now() WHERE id = $1
            """);
        command.Parameters.Add(new() { Value = id });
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

    private static async Task<PlanJob?> ReadAsync(NpgsqlCommand command, CancellationToken ct) => await ReadAllAsync(command, ct) is [var first, ..] ? first : null;

    private static async Task<IReadOnlyList<PlanJob>> ReadAllAsync(NpgsqlCommand command, CancellationToken ct)
    {
        await using var reader = await command.ExecuteReaderAsync(ct);
        var jobs = new List<PlanJob>();
        while (await reader.ReadAsync(ct))
        {
            jobs.Add(await ReadJobAsync(reader, ct));
        }

        return jobs;
    }

    private static async Task<PlanJob> ReadJobAsync(NpgsqlDataReader reader, CancellationToken ct)
    {
        async Task<JsonElement?> Json(int column)
        {
            if (await reader.IsDBNullAsync(column, ct))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(reader.GetString(column));
            return doc.RootElement.Clone();
        }

        return new PlanJob(
            reader.GetGuid(0),
            ParseStatus(reader.GetString(1)),
            reader.GetGuid(2),
            reader.GetString(3),
            reader.GetInt32(4),
            await reader.IsDBNullAsync(5, ct) ? null : reader.GetInt32(5),
            await reader.IsDBNullAsync(6, ct) ? null : reader.GetDouble(6),
            await reader.IsDBNullAsync(7, ct) ? null : reader.GetString(7),
            reader.GetInt32(8),
            await reader.IsDBNullAsync(9, ct) ? null : reader.GetString(9),
            await Json(10),
            await Json(11),
            await Json(12),
            await Json(13),
            await Json(14),
            await Json(15),
            await Json(16),
            await Json(17),
            reader.GetFieldValue<DateTimeOffset>(18),
            reader.GetFieldValue<DateTimeOffset>(19),
            await Json(20),
            await Json(21));
    }

    public static string StatusName(PlanJobStatus status) => status == PlanJobStatus.NeedsScale ? "needs_scale" : status.ToString().ToLowerInvariant();

    private static PlanJobStatus ParseStatus(string text) => text == "needs_scale" ? PlanJobStatus.NeedsScale : Enum.Parse<PlanJobStatus>(text, ignoreCase: true);
}
