using BuildingEngine.Platform.Steps;

namespace BuildingEngine.Platform.Jobs;

/// <summary>Runs plan jobs: fetch the page from Documents, send it to Walls, store the walls.</summary>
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
            var documents = scope.ServiceProvider.GetRequiredService<DocumentsClient>();
            var walls = scope.ServiceProvider.GetRequiredService<WallsClient>();
            var page = await documents.GetVectorPageAsync(job.DocumentId, job.Page, ct);
            var result = await walls.DetectAsync(page, job.MetersPerPoint, ct);
            await store.SucceedAsync(job.Id, result, ct);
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

    [LoggerMessage(Level = LogLevel.Warning, Message = "Plan job {JobId} failed on attempt {Attempt}")]
    private static partial void LogFailed(ILogger logger, Exception exception, Guid jobId, int attempt);

    [LoggerMessage(Level = LogLevel.Error, Message = "The plan job queue could not be read")]
    private static partial void LogQueueError(ILogger logger, Exception exception);
}
