using System.Diagnostics;
using Squid.Core.Services.ProjectTriggers.Runtime;
using Squid.Message.Commands.ProjectTriggers;

namespace Squid.Core.Handlers.CommandHandlers.ProjectTriggers;

public sealed class ProcessProjectTriggersCommandHandler(IProjectTriggerDueScanner scanner, IProjectTriggerWorker worker)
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

        return new ProcessProjectTriggersResponse();
    }

    private async Task ProcessRunsAsync(int batchSize, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        int executed, dispatched;
        do
        {
            try
            {
                executed = await worker.ExecutePendingAsync(batchSize, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                dispatched = await worker.DispatchPendingAsync(batchSize, cancellationToken).ConfigureAwait(false);
            }
        } while ((executed == batchSize || dispatched == batchSize) && Stopwatch.GetElapsedTime(started) < TimeSpan.FromMinutes(1));
    }
}
