using Microsoft.Extensions.Options;

namespace Atlas.Api.Domain;

/// <summary>
/// Flips sessions that missed their heartbeats to stale (decisions.md §4)
/// even when the agent never calls back. Tool calls also detect staleness
/// lazily, so correctness does not depend on this loop — it keeps the
/// read model honest for humans watching a dead session.
/// </summary>
public sealed class SessionStaleSweeper(
    SessionService sessions,
    IOptions<AgentSessionOptions> options,
    ILogger<SessionStaleSweeper> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(Math.Max(1, options.Value.SweepIntervalSeconds)));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    var swept = await sessions.SweepStaleAsync(stoppingToken);
                    if (swept > 0) logger.LogInformation("Marked {Count} agent session(s) stale", swept);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // The database may not be migrated yet (fresh checkout,
                    // test host before MigrateUp). Try again next tick.
                    logger.LogDebug(ex, "Stale-session sweep skipped");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
