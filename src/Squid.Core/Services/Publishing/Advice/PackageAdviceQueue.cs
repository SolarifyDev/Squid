using Squid.Core.Services.Jobs;
using Squid.Core.Settings.Publishing;
using Squid.Message.Commands.Publishing;

namespace Squid.Core.Services.Publishing.Advice;

internal interface IPackageAdviceQueue : IScopedDependency
{
    /// <summary>Has some server answer the question soon. Never throws: one that is not queued is found by the minute sweep. Queueing it twice does no harm.</summary>
    void Answer(int adviceId);

    /// <summary>The net under it: ends the questions that were left too often, queues the others nobody works on, and deletes failed ones that are old.</summary>
    Task SweepAsync(CancellationToken ct);
}

internal sealed class PackageAdviceQueue(ISquidBackgroundJobClient jobs, IPackageAdviceStore store, PackageAdviceSetting setting) : IPackageAdviceQueue
{
    private const int DuePerSweep = 200;

    public void Answer(int adviceId)
    {
        try
        {
            jobs.Enqueue<IMediator>(mediator => mediator.SendAsync<AnswerPackageAdviceCommand, AnswerPackageAdviceResponse>(new AnswerPackageAdviceCommand { AdviceId = adviceId }, CancellationToken.None));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Package advice: question {AdviceId} could not be queued; the next sweep finds it", adviceId);
        }
    }

    public async Task SweepAsync(CancellationToken ct)
    {
        await store.EndInterruptedAsync(setting.MaxFailures, ct).ConfigureAwait(false);

        foreach (var adviceId in await store.FindDueAsync(DuePerSweep, ct).ConfigureAwait(false)) Answer(adviceId);

        await store.DeleteFailedAsync(setting.KeepFailed, ct).ConfigureAwait(false);
    }
}
