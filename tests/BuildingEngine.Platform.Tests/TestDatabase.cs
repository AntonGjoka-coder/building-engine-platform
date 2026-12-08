using Npgsql;

namespace BuildingEngine.Platform.Tests;

/// <summary>
/// A fresh PostgreSQL database for one test class, dropped afterwards. The server comes from ENGINE_TEST_DB
/// (a connection string for a user that may create databases), by default a local server with postgres/postgres.
/// </summary>
public sealed class TestDatabase : IAsyncLifetime
{
    private static readonly string Admin = Environment.GetEnvironmentVariable("ENGINE_TEST_DB")
        ?? "Host=localhost;Port=5432;Username=postgres;Password=postgres;Database=postgres";

    private readonly string name = "engine_test_" + Guid.NewGuid().ToString("N");

    public string ConnectionString => new NpgsqlConnectionStringBuilder(Admin) { Database = name, Pooling = false }.ConnectionString;

    public async Task InitializeAsync()
    {
        await using var admin = new NpgsqlConnection(Admin);
        await admin.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE DATABASE {name}", admin);
        await create.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        await using var admin = new NpgsqlConnection(Admin);
        await admin.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {name} WITH (FORCE)", admin);
        await drop.ExecuteNonQueryAsync();
    }
}
