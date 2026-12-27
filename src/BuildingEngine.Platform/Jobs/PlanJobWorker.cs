using System.Text.Json;
using BuildingEngine.Platform.Plans;
using BuildingEngine.Platform.Steps;

namespace BuildingEngine.Platform.Jobs;

/// <summary>
/// Runs plan jobs: fetch the page from Documents, read its scale (Scale), then run Walls and Openings (with the architect's lessons), Rooms, Heights,
/// RoomTypes and Fixtures (each with the architect's lessons) and Building in order, each with the answers of the steps before it. Each answer is stored as it comes, so a retry skips the steps already
/// done. A scale given with the upload (or by the architect) wins over the page's; when there is none and the page's
/// cannot be read, the job waits for the architect.
/// </summary>
public sealed partial class PlanJobWorker(IServiceScopeFactory scopes, JobOptions options, ILogger<PlanJobWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            bool worked;
            try
            {
                worked = await RunOneAsync(stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // The database is unreachable, say: wait and try again rather than stop the worker.
                LogQueueError(logger, e);
                worked = false;
            }

            if (!worked)
            {
                try
                {
                    await Task.Delay(options.PollInterval, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    /// <summary>Runs the next due job, if any. Returns false when there was none.</summary>
    public async Task<bool> RunOneAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<PlanJobStore>();
        if (await store.ClaimAsync(ct) is not { } job)
        {
            return false;
        }

        try
        {
            var services = scope.ServiceProvider;
            var page = await services.GetRequiredService<DocumentsClient>().GetVectorPageAsync(job.DocumentId, job.Page, ct);

            async Task<JsonElement> Step(PlanStep step, JsonElement? stored, Func<Task<JsonElement>> run)
            {
                if (stored is { } done)
                {
                    return done;
                }

                var result = await run();
                await store.SaveStepAsync(job.Id, step, result, ct);
                return result;
            }

            var reading = await Step(PlanStep.Scale, job.ScaleReading, () => services.GetRequiredService<ScaleClient>().ResolveAsync(page, ct));
            var metersPerPoint = job.MetersPerPoint;
            if (metersPerPoint is null)
            {
                if (reading.GetProperty("outcome").GetString() == "established"
                    && reading.GetProperty("ratio").GetInt32() is var ratio
                    && reading.GetProperty("metersPerPoint").GetDouble() is var read)
                {
                    await store.UsePageScaleAsync(job.Id, ratio, read, ct);
                    metersPerPoint = read;
                }
                else
                {
                    var issue = reading.TryGetProperty("issue", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() : null;
                    await store.WaitForScaleAsync(job.Id, $"The page's scale could not be read{(issue is null ? "." : $": {issue}")} Give the scale to go on.", ct);
                    LogNeedsScale(logger, job.Id);
                    return true;
                }
            }

            var geometryLessons = services.GetRequiredService<WallLessonStore>();
            var walls = await Step(PlanStep.Walls, job.Walls, async () =>
            {
                var lessons = await geometryLessons.WallsAsync(ct);
                return await services.GetRequiredService<WallsClient>().DetectAsync(page, metersPerPoint.Value, lessons.Select(l => (object)new { layer = l.Layer }), ct);
            });
            var openings = await Step(PlanStep.Openings, job.Openings, async () =>
            {
                var lessons = await geometryLessons.OpeningsAsync(ct);
                return await services.GetRequiredService<OpeningsClient>().ClassifyAsync(page, walls, lessons.Select(l => (object)new { signature = l.Signature, kind = l.Kind }), ct);
            });
            var rooms = await Step(PlanStep.Rooms, job.Rooms, () => services.GetRequiredService<RoomsClient>().DetectAsync(page, walls, openings, ct));
            var heights = await Step(PlanStep.Heights, job.Heights, () => services.GetRequiredService<HeightsClient>().ReadAsync(page, walls, rooms, ct));
            var roomTypes = await Step(PlanStep.RoomTypes, job.RoomTypes, async () =>
            {
                var lessons = await services.GetRequiredService<LessonStore>().ListAsync(ct);
                var read = await services.GetRequiredService<RoomTypesClient>().ClassifyAsync(rooms, lessons.Select(l => (object)new { label = l.Label, type = l.Type }), ct);
                return ArchitectWork.RoomTypes(job.Kept, rooms, read);
            });
            var fixtures = await Step(PlanStep.Fixtures, job.Fixtures, async () =>
            {
                if (ArchitectWork.Fixtures(job.Kept, rooms) is { } theirs)
                {
                    return theirs;
                }

                var lessons = await services.GetRequiredService<FixtureLessonStore>().ListAsync(ct);
                // The plan's own symbols come last: the latest word on a code wins.
                var symbols = await store.SymbolsAsync(job.Id, ct);
                return await services.GetRequiredService<FixturesClient>().DetectAsync(page, rooms, walls, roomTypes,
                    lessons.Select(l => (object)new { signature = l.Signature, code = l.Code, type = l.Type })
                        .Concat(symbols.Select(s => (object)new { signature = (string?)null, code = s.Key, type = s.Value })), ct);
            });
            await Step(PlanStep.Model, job.Model, () => services.GetRequiredService<BuildingClient>().AssembleAsync(walls, openings, rooms, roomTypes, fixtures, heights, ct));
            await store.SucceedAsync(job.Id, ct);
            LogSucceeded(logger, job.Id, job.Attempts);
        }
        catch (StepFailedException e)
        {
            LogFailed(logger, e, job.Id, job.Attempts);
            await store.FailAsync(job, e.Message, e.Permanent, CancellationToken.None);
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            LogFailed(logger, e, job.Id, job.Attempts);
            await store.FailAsync(job, $"A step service could not be reached: {e.Message}", permanent: false, CancellationToken.None);
        }

        return true;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Plan job {JobId} succeeded on attempt {Attempt}")]
    private static partial void LogSucceeded(ILogger logger, Guid jobId, int attempt);

    [LoggerMessage(Level = LogLevel.Information, Message = "Plan job {JobId} waits for the architect to give its scale")]
    private static partial void LogNeedsScale(ILogger logger, Guid jobId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Plan job {JobId} failed on attempt {Attempt}")]
    private static partial void LogFailed(ILogger logger, Exception exception, Guid jobId, int attempt);

    [LoggerMessage(Level = LogLevel.Error, Message = "The plan job queue could not be read")]
    private static partial void LogQueueError(ILogger logger, Exception exception);
}
