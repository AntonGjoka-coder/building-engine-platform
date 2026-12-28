using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace BuildingEngine.Companies;

/// <summary>A jsonb parameter.</summary>
public sealed record Jsonb(string Text)
{
    public static Jsonb Of<T>(T value) => new(JsonSerializer.Serialize(value, JsonSerializerOptions.Web));
}

/// <summary>The service's own PostgreSQL database: its tables, and queries with positional parameters ($1, $2 ...).</summary>
public sealed class Db(NpgsqlDataSource source, IConfiguration configuration)
{
    /// <summary>Every row belongs to a company, directly or through its project; every query of a signed-in user names it.</summary>
    private const string Schema = """
        CREATE TABLE IF NOT EXISTS companies (
            id         uuid PRIMARY KEY,
            name       text NOT NULL,
            slug       text NOT NULL,
            created_at timestamptz NOT NULL DEFAULT now()
        );
        CREATE UNIQUE INDEX IF NOT EXISTS companies_slug ON companies (lower(slug));
        CREATE TABLE IF NOT EXISTS roles (
            id          uuid PRIMARY KEY,
            company_id  uuid NOT NULL REFERENCES companies ON DELETE CASCADE,
            name        text NOT NULL,
            description text NOT NULL DEFAULT '',
            permissions text[] NOT NULL,
            is_owner    boolean NOT NULL DEFAULT false,
            position    integer NOT NULL DEFAULT 100,
            UNIQUE (company_id, name)
        );
        CREATE TABLE IF NOT EXISTS users (
            id            uuid PRIMARY KEY,
            company_id    uuid NOT NULL REFERENCES companies ON DELETE CASCADE,
            role_id       uuid NOT NULL REFERENCES roles,
            name          text NOT NULL,
            email         text NOT NULL,
            password_hash text,
            invite_hash   text UNIQUE,
            invite_until  timestamptz,
            active        boolean NOT NULL DEFAULT true,
            created_at    timestamptz NOT NULL DEFAULT now()
        );
        CREATE UNIQUE INDEX IF NOT EXISTS users_email ON users (lower(email));
        CREATE TABLE IF NOT EXISTS sessions (
            token_hash text PRIMARY KEY,
            user_id    uuid NOT NULL REFERENCES users ON DELETE CASCADE,
            expires_at timestamptz NOT NULL
        );
        CREATE TABLE IF NOT EXISTS projects (
            id          uuid PRIMARY KEY,
            company_id  uuid NOT NULL REFERENCES companies ON DELETE CASCADE,
            name        text NOT NULL,
            location    text NOT NULL DEFAULT '',
            description text NOT NULL DEFAULT '',
            stage       text NOT NULL DEFAULT 'plan' CHECK (stage IN ('plan', 'review', 'costing', 'pricing', 'published')),
            listing     text NOT NULL DEFAULT 'sale' CHECK (listing IN ('sale', 'preview')),
            cost        jsonb,
            created_at  timestamptz NOT NULL DEFAULT now()
        );
        CREATE TABLE IF NOT EXISTS members (
            project_id uuid NOT NULL REFERENCES projects ON DELETE CASCADE,
            user_id    uuid NOT NULL REFERENCES users ON DELETE CASCADE,
            task       text NOT NULL DEFAULT '',
            PRIMARY KEY (project_id, user_id)
        );
        CREATE TABLE IF NOT EXISTS events (
            id         bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            project_id uuid NOT NULL REFERENCES projects ON DELETE CASCADE,
            user_name  text NOT NULL,
            action     text NOT NULL,
            note       text NOT NULL DEFAULT '',
            at         timestamptz NOT NULL DEFAULT now()
        );
        CREATE TABLE IF NOT EXISTS floors (
            id            uuid PRIMARY KEY,
            project_id    uuid NOT NULL REFERENCES projects ON DELETE CASCADE,
            name          text NOT NULL,
            level         integer NOT NULL,
            plan_id       uuid NOT NULL,
            plan_status   text NOT NULL DEFAULT 'queued',
            plan_error    text,
            plan_version  text NOT NULL DEFAULT '',
            snapshot      jsonb,
            fixture_items jsonb NOT NULL DEFAULT '{}'
        );
        CREATE INDEX IF NOT EXISTS floors_plan ON floors (plan_id);
        CREATE TABLE IF NOT EXISTS apartments (
            id       uuid PRIMARY KEY,
            floor_id uuid NOT NULL REFERENCES floors ON DELETE CASCADE,
            code     text NOT NULL,
            room_ids integer[] NOT NULL,
            status   text NOT NULL DEFAULT 'available' CHECK (status IN ('available', 'reserved', 'sold', 'hidden')),
            price    numeric(14, 2) CHECK (price >= 0),
            note     text NOT NULL DEFAULT ''
        );
        CREATE TABLE IF NOT EXISTS catalog (
            id         uuid PRIMARY KEY,
            company_id uuid NOT NULL REFERENCES companies ON DELETE CASCADE,
            category   text NOT NULL,
            name       text NOT NULL,
            symbol     text NOT NULL DEFAULT '',
            unit       text NOT NULL,
            price      numeric(14, 4) CHECK (price >= 0),
            waste      numeric(6, 2) NOT NULL DEFAULT 0,
            basis      text NOT NULL,
            match      text NOT NULL DEFAULT '',
            norm       numeric(14, 5),
            active     boolean NOT NULL DEFAULT true,
            position   integer NOT NULL DEFAULT 1000
        );
        CREATE UNIQUE INDEX IF NOT EXISTS catalog_symbol ON catalog (company_id, lower(symbol)) WHERE symbol <> '';
        CREATE TABLE IF NOT EXISTS symbol_lessons (
            company_id uuid NOT NULL REFERENCES companies ON DELETE CASCADE,
            key        text NOT NULL,
            item_id    uuid NOT NULL REFERENCES catalog ON DELETE CASCADE,
            PRIMARY KEY (company_id, key)
        );
        CREATE TABLE IF NOT EXISTS extras (
            id           uuid PRIMARY KEY,
            project_id   uuid NOT NULL REFERENCES projects ON DELETE CASCADE,
            item_id      uuid NOT NULL REFERENCES catalog ON DELETE CASCADE,
            quantity     numeric(14, 3) NOT NULL,
            note         text NOT NULL DEFAULT ''
        );
        CREATE TABLE IF NOT EXISTS requests (
            id           uuid PRIMARY KEY,
            apartment_id uuid NOT NULL REFERENCES apartments ON DELETE CASCADE,
            token_hash   text NOT NULL UNIQUE,
            name         text NOT NULL,
            contact      text NOT NULL,
            layout       jsonb,
            status       text NOT NULL DEFAULT 'new' CHECK (status IN ('new', 'answered', 'accepted', 'declined')),
            price        numeric(14, 2) CHECK (price >= 0),
            created_at   timestamptz NOT NULL DEFAULT now()
        );
        CREATE TABLE IF NOT EXISTS messages (
            id         bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
            request_id uuid NOT NULL REFERENCES requests ON DELETE CASCADE,
            author     text NOT NULL,
            from_team  boolean NOT NULL,
            text       text NOT NULL,
            at         timestamptz NOT NULL DEFAULT now()
        );
        CREATE TABLE IF NOT EXISTS packages (
            id          uuid PRIMARY KEY,
            company_id  uuid NOT NULL REFERENCES companies ON DELETE CASCADE,
            name        text NOT NULL,
            description text NOT NULL DEFAULT '',
            markup      numeric(6, 2) NOT NULL DEFAULT 0,
            swaps       jsonb NOT NULL DEFAULT '[]',
            position    integer NOT NULL DEFAULT 0
        );
        -- Columns that came after the first version, for the databases made with it.
        ALTER TABLE catalog ADD COLUMN IF NOT EXISTS supplier text NOT NULL DEFAULT '', ADD COLUMN IF NOT EXISTS pack numeric(14, 4) CHECK (pack > 0), ADD COLUMN IF NOT EXISTS work boolean NOT NULL DEFAULT false;
        ALTER TABLE catalog ADD COLUMN IF NOT EXISTS shape jsonb, ADD COLUMN IF NOT EXISTS option jsonb;
        CREATE TABLE IF NOT EXISTS catalog_models (item_id uuid PRIMARY KEY REFERENCES catalog ON DELETE CASCADE, version text NOT NULL, glb bytea NOT NULL);
        CREATE TABLE IF NOT EXISTS photos (
            id            uuid PRIMARY KEY,
            project_id    uuid NOT NULL REFERENCES projects ON DELETE CASCADE,
            apartment_ids uuid[] NOT NULL DEFAULT '{}',
            caption       text NOT NULL DEFAULT '',
            type          text NOT NULL,
            file          bytea NOT NULL,
            small_type    text NOT NULL,
            small         bytea NOT NULL,
            position      integer NOT NULL,
            created_at    timestamptz NOT NULL DEFAULT now()
        );
        -- A person without a company is kept as one of their own, with a role that may do nothing of a company's.
        ALTER TABLE companies ADD COLUMN IF NOT EXISTS person boolean NOT NULL DEFAULT false;
        CREATE TABLE IF NOT EXISTS ads (
            id          uuid PRIMARY KEY,
            company_id  uuid NOT NULL REFERENCES companies ON DELETE CASCADE,
            title       text NOT NULL,
            location    text NOT NULL,
            description text NOT NULL DEFAULT '',
            price       numeric(14, 2) CHECK (price >= 0),
            area        double precision NOT NULL,
            bedrooms    integer NOT NULL,
            bathrooms   integer NOT NULL,
            level       integer NOT NULL,
            floors      integer NOT NULL,
            contact     text NOT NULL,
            status      text NOT NULL DEFAULT 'available' CHECK (status IN ('available', 'reserved', 'sold', 'hidden')),
            lat         double precision,
            lng         double precision,
            created_at  timestamptz NOT NULL DEFAULT now()
        );
        CREATE INDEX IF NOT EXISTS ads_company ON ads (company_id);
        ALTER TABLE photos ADD COLUMN IF NOT EXISTS ad_id uuid REFERENCES ads ON DELETE CASCADE, ALTER COLUMN project_id DROP NOT NULL;
        CREATE INDEX IF NOT EXISTS photos_ad ON photos (ad_id);
        ALTER TABLE requests ADD COLUMN IF NOT EXISTS kind text NOT NULL DEFAULT 'question' CHECK (kind IN ('question', 'reserve', 'buy'));
        CREATE INDEX IF NOT EXISTS photos_project ON photos (project_id);
        ALTER TABLE projects ADD COLUMN IF NOT EXISTS overhead numeric(5, 2) NOT NULL DEFAULT 0, ADD COLUMN IF NOT EXISTS contingency numeric(5, 2) NOT NULL DEFAULT 0,
            ADD COLUMN IF NOT EXISTS vat numeric(5, 2) NOT NULL DEFAULT 18, ADD COLUMN IF NOT EXISTS lat double precision, ADD COLUMN IF NOT EXISTS lng double precision;
        ALTER TABLE apartments ADD COLUMN IF NOT EXISTS buyer text NOT NULL DEFAULT '', ADD COLUMN IF NOT EXISTS reserved_until date;
        ALTER TABLE requests ADD COLUMN IF NOT EXISTS package jsonb, ADD COLUMN IF NOT EXISTS answers jsonb, ADD COLUMN IF NOT EXISTS days integer;
        """;

    /// <summary>Makes the tables, and first the database when the server does not have it: an engine set up before this service existed has only the Platform's.</summary>
    public async Task MigrateAsync(CancellationToken ct)
    {
        try
        {
            await using var connection = await source.OpenConnectionAsync(ct);
        }
        catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.InvalidCatalogName)
        {
            // The data source keeps the password to itself.
            var target = new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("Companies"));
            var name = target.Database!.Replace("\"", "\"\"", StringComparison.Ordinal);
            await using var server = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(target.ConnectionString) { Database = "postgres", Pooling = false }.ConnectionString);
            await server.OpenAsync(ct);
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{name}\"", server);
            await create.ExecuteNonQueryAsync(ct);
        }

        await ExecuteAsync("SELECT pg_advisory_lock(5110);" + Schema + "SELECT pg_advisory_unlock(5110);", ct);
    }

    public async Task<List<T>> ListAsync<T>(string sql, Func<NpgsqlDataReader, T> read, CancellationToken ct, params object?[] args)
    {
        await using var command = Command(sql, args);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var rows = new List<T>();
        while (await reader.ReadAsync(ct))
        {
            rows.Add(read(reader));
        }

        return rows;
    }

    public async Task<T?> FirstAsync<T>(string sql, Func<NpgsqlDataReader, T> read, CancellationToken ct, params object?[] args)
        where T : class => (await ListAsync(sql, read, ct, args)).FirstOrDefault();

    public async Task<bool> ExistsAsync(string sql, CancellationToken ct, params object?[] args) => (await ListAsync(sql, r => true, ct, args)).Count > 0;

    /// <summary>The number of rows changed.</summary>
    public async Task<int> ExecuteAsync(string sql, CancellationToken ct, params object?[] args)
    {
        await using var command = Command(sql, args);
        return await command.ExecuteNonQueryAsync(ct);
    }

    /// <summary>Several statements that hold together or not at all.</summary>
    public async Task TogetherAsync(IEnumerable<(string Sql, object?[] Args)> statements, CancellationToken ct)
    {
        await using var connection = await source.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        foreach (var (sql, args) in statements)
        {
            await using var command = new NpgsqlCommand(sql, connection, transaction);
            Add(command, args);
            await command.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
    }

    private NpgsqlCommand Command(string sql, object?[] args)
    {
        var command = source.CreateCommand(sql);
        Add(command, args);
        return command;
    }

    private static void Add(NpgsqlCommand command, object?[] args)
    {
        foreach (var arg in args)
        {
            command.Parameters.Add(arg is Jsonb json
                ? new NpgsqlParameter { Value = json.Text, NpgsqlDbType = NpgsqlDbType.Jsonb }
                : new NpgsqlParameter { Value = arg ?? DBNull.Value });
        }
    }
}

internal static class ReaderExtensions
{
    public static string? Text(this NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i);

    public static decimal? Number(this NpgsqlDataReader r, int i) => r.IsDBNull(i) ? null : r.GetDecimal(i);

    public static DateTimeOffset Time(this NpgsqlDataReader r, int i) => r.GetFieldValue<DateTimeOffset>(i);

    public static T? Json<T>(this NpgsqlDataReader r, int i)
        where T : class => r.IsDBNull(i) ? null : JsonSerializer.Deserialize<T>(r.GetString(i), JsonSerializerOptions.Web);
}
