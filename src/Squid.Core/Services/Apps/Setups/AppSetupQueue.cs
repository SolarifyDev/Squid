using Squid.Core.Services.Jobs;
using Squid.Message.Commands.Apps;

namespace Squid.Core.Services.Apps.Setups;

public interface IAppSetupQueue : IScopedDependency
{
    /// <summary>Has some server continue the run soon. Never throws: a run that is not queued, or whose job is lost, is found by the minute sweep. Queueing it twice does no harm, one of the two finds nothing to do.</summary>
    void Continue(int runId);
}

public sealed class AppSetupQueue(ISquidBackgroundJobClient jobs) : IAppSetupQueue
{
    public void Continue(int runId)
    {
        try
        {
            jobs.Enqueue<IMediator>(mediator => mediator.SendAsync<AdvanceAppSetupCommand, AdvanceAppSetupResponse>(new AdvanceAppSetupCommand { SetupId = runId }, CancellationToken.None));
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "App setup: run {RunId} could not be queued; the next sweep continues it", runId);
        }
    }
}
