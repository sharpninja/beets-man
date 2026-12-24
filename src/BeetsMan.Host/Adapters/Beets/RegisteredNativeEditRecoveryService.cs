using BeetsMan.Host.Application;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Host.Adapters.Beets;

/// <summary>Reconciles retained Registered native submissions after the owning Host starts.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation uses the same mutation lane as current authenticated submissions.</remarks>
internal sealed class RegisteredNativeEditRecoveryService(HostRegisteredNativeEdits edits, ILogger<RegisteredNativeEditRecoveryService> logger)
    : BackgroundService
{
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var retry = new PeriodicTimer(RetryInterval);
        do
        {
            try
            {
                var result = await edits.RecoverPreparedAsync(stoppingToken).ConfigureAwait(false);
                if (result is HostOutcome<RegisteredNativeRecoveryPass>.Unavailable unavailable)
                    logger.LogWarning("Could not read prepared Registered native edits. Code {FailureCode}.", unavailable.Code);
                else if (result is HostOutcome<RegisteredNativeRecoveryPass>.Success { Value.Retry: > 0 } pending)
                    logger.LogWarning("Registered native edits still awaiting native readback: {PendingCount}.", pending.Value.Retry);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                logger.LogError(error, "Could not recover prepared Registered native edits.");
            }
        } while (await retry.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}
