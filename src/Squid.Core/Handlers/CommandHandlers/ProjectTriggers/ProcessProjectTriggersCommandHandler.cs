using System.Diagnostics;
using Squid.Core.Services.ProjectTriggers.Runtime;
using Squid.Message.Commands.ProjectTriggers;

namespace Squid.Core.Handlers.CommandHandlers.ProjectTriggers;

public sealed class ProcessProjectTriggersCommandHandler(
    IProjectTriggerDueScanner scanner,
    IProjectTriggerWorker worker,
    IProjectTriggerRunRetention retention = null)
    : ICommandHandler<ProcessProjectTriggersCommand, ProcessProjectTriggersResponse>
{
    public async Task<ProcessProjectTriggersResponse> Handle(IReceiveContext<ProcessProjectTriggersCommand> context, CancellationToken cancellationToken)
    {
        const int batchSize = ProjectTriggerRunPolicy.MaxBatchSize;

        var scan = scanner.ScanDueAsync(batchSize, cancellationToken);
        await Task.WhenAll(scan, ProcessRunsAsync(batchSize, cancellationToken)).ConfigureAwait(false);

        // The first drain may have completed before the scan committed newly discovered versions.
        if (await scan.ConfigureAwait(false) > 0)
            await ProcessRunsAsync(batchSize, cancellationToken).ConfigureAwait(false);

        if (retention != null && !cancellationToken.IsCancellationRequested)
        {
            try
            {
                await retention.PurgeExpiredRunsAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                Log.Warning(ex, "Failed to purge expired project trigger runs");
            }
        }

        return new ProcessProjectTriggersResponse();
    }

    private async Task ProcessRunsAsync(int batchSize, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        int executed, dispatched;
        do
        {
            Exception executeError = null;
            executed = 0;
            dispatched = 0;

            try
            {
                executed = await worker.ExecutePendingAsync(batchSize, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                executeError = ex;
                throw;
            }
            finally
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    try
                    {
                        dispatched = await worker.DispatchPendingAsync(batchSize, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception dispatchEx) when (executeError != null)
                    {
                        Log.Warning(dispatchEx, "DispatchPendingAsync failed after ExecutePendingAsync threw {ErrorType}", executeError.GetType().Name);
                    }
                }
            }
        } while ((executed == batchSize || dispatched == batchSize) && Stopwatch.GetElapsedTime(started) < TimeSpan.FromMinutes(1));
    }
}
