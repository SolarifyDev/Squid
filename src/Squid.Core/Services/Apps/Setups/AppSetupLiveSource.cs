using System.Globalization;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Services.Publishing.Advice.Failures;

namespace Squid.Core.Services.Apps.Setups;

/// <summary>A run that publishes an app: only its state. The steps and the log of its deployment are the task's own stream, with the task's own permissions.</summary>
public sealed class AppSetupLiveSource(IAppSetupDataProvider data, IFailureAdviceOffer advice) : ILiveSource
{
    public string Kind => LiveTopic.AppSetupKind;

    public async Task<LiveReading> ReadAsync(string id, long? after, int take, CancellationToken ct)
    {
        var state = await data.FindAsync(int.Parse(id, CultureInfo.InvariantCulture), ct).ConfigureAwait(false);

        if (state == null) return null;

        var run = AppSetupProjection.Describe(state);

        await advice.OfferAsync(run.Help, run.ResultCode, run.TaskId, state.Run.SpaceId, ct).ConfigureAwait(false);

        return new LiveReading(run, [], [], AppSetupProjection.IsOver(state.Run.Status));
    }
}
