using System.Text.Json;
using BuildingEngine.Platform.Jobs;
using Npgsql;

namespace BuildingEngine.Platform.Tests;

public sealed class PlanJobStoreTests(TestDatabase database) : IClassFixture<TestDatabase>, IAsyncLifetime
{
    private NpgsqlDataSource db = null!;

    private PlanJobStore Store(int maxAttempts = 3, TimeSpan? lease = null) =>
        new(db, new JobOptions { MaxAttempts = maxAttempts, RetryDelay = TimeSpan.Zero, Lease = lease ?? TimeSpan.FromMinutes(5) });

    public async Task InitializeAsync()
    {
        db = NpgsqlDataSource.Create(database.ConnectionString);
        await Store().MigrateAsync(CancellationToken.None);
        await using var clear = db.CreateCommand("DELETE FROM plan_jobs");
        await clear.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync() => await db.DisposeAsync();

    private static Task<PlanJob> Enqueue(PlanJobStore store) => store.EnqueueAsync(Guid.NewGuid(), "plan.pdf", 1, 100, 0.0353, CancellationToken.None);

    [Fact]
    public async Task A_claimed_job_is_running_and_stores_each_steps_answer()
    {
        var store = Store();
        var queued = await Enqueue(store);

        var job = await store.ClaimAsync(CancellationToken.None);
        Assert.Equal(queued.Id, job!.Id);
        Assert.Equal(PlanJobStatus.Running, job.Status);
        Assert.Equal(1, job.Attempts);
        Assert.Null(await store.ClaimAsync(CancellationToken.None));

        await store.SaveStepAsync(job.Id, PlanStep.Walls, JsonSerializer.SerializeToElement(new { walls = Array.Empty<int>() }), CancellationToken.None);
        var halfway = await store.GetAsync(job.Id, CancellationToken.None);
        Assert.Equal(PlanJobStatus.Running, halfway!.Status);
        Assert.NotNull(halfway.Walls);
        Assert.Null(halfway.Openings);

        await store.SaveStepAsync(job.Id, PlanStep.Openings, JsonSerializer.SerializeToElement(new { openings = Array.Empty<int>() }), CancellationToken.None);
        await store.SaveStepAsync(job.Id, PlanStep.Rooms, JsonSerializer.SerializeToElement(new { rooms = Array.Empty<int>() }), CancellationToken.None);
        await store.SucceedAsync(job.Id, CancellationToken.None);
        var done = await store.GetAsync(job.Id, CancellationToken.None);
        Assert.Equal(PlanJobStatus.Succeeded, done!.Status);
        Assert.Equal(JsonValueKind.Array, done.Walls!.Value.GetProperty("walls").ValueKind);
        Assert.Equal(JsonValueKind.Array, done.Openings!.Value.GetProperty("openings").ValueKind);
        Assert.Equal(JsonValueKind.Array, done.Rooms!.Value.GetProperty("rooms").ValueKind);
    }

    [Fact]
    public async Task Temporary_failures_are_retried_until_the_last_attempt()
    {
        var store = Store(maxAttempts: 2);
        await Enqueue(store);

        var first = await store.ClaimAsync(CancellationToken.None);
        await store.FailAsync(first!, "walls answered 503", permanent: false, CancellationToken.None);
        var again = await store.ClaimAsync(CancellationToken.None);
        Assert.Equal(2, again!.Attempts);
        await store.FailAsync(again, "walls answered 503", permanent: false, CancellationToken.None);

        var failed = await store.GetAsync(first!.Id, CancellationToken.None);
        Assert.Equal(PlanJobStatus.Failed, failed!.Status);
        Assert.Equal("walls answered 503", failed.Error);
        Assert.Null(await store.ClaimAsync(CancellationToken.None));
    }

    [Fact]
    public async Task A_refused_input_fails_at_once()
    {
        var store = Store();
        await Enqueue(store);

        var job = await store.ClaimAsync(CancellationToken.None);
        await store.FailAsync(job!, "not a vector page", permanent: true, CancellationToken.None);

        Assert.Equal(PlanJobStatus.Failed, (await store.GetAsync(job!.Id, CancellationToken.None))!.Status);
    }

    [Fact]
    public async Task A_job_whose_worker_died_is_taken_over_when_its_lease_runs_out()
    {
        var store = Store(lease: TimeSpan.FromMilliseconds(50));
        await Enqueue(store);

        var first = await store.ClaimAsync(CancellationToken.None);
        await Task.Delay(200);
        var takenOver = await store.ClaimAsync(CancellationToken.None);

        Assert.Equal(first!.Id, takenOver!.Id);
        Assert.Equal(2, takenOver.Attempts);
    }

    [Fact]
    public async Task Workers_claiming_at_the_same_time_get_different_jobs()
    {
        var store = Store();
        for (var i = 0; i < 10; i++)
        {
            await Enqueue(store);
        }

        var claims = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => store.ClaimAsync(CancellationToken.None)));

        Assert.Equal(10, claims.Select(c => c!.Id).Distinct().Count());
    }
}
