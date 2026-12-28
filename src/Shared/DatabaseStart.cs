using Npgsql;

namespace BuildingEngine;

/// <summary>Waits for a database server that is still starting, as after the computer was restarted, when nothing keeps the services' order.</summary>
internal static partial class DatabaseStart
{
    private static readonly TimeSpan Pause = TimeSpan.FromSeconds(2), Longest = TimeSpan.FromMinutes(2);

    public static async Task RunAsync(Func<Task> work, ILogger logger)
    {
        for (var until = DateTime.UtcNow + Longest; ; await Task.Delay(Pause))
        {
            try
            {
                await work();
                return;
            }
            catch (NpgsqlException e) when (e.IsTransient && DateTime.UtcNow < until)
            {
                NotReady(logger, e.Message);
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The database is not ready, trying again: {Reason}")]
    private static partial void NotReady(ILogger logger, string reason);
}
