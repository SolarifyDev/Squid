using System.Globalization;
using Squid.Core.Services.LiveEvents;

namespace Squid.Core.Services.Apps.Setups;

/// <summary>A run that publishes an app: only its state. The steps and the log of its deployment are the task's own stream, with the task's own permissions.</summary>
public sealed class AppSetupLiveSource(IAppSetupDataProvider data) : ILiveSource
{
    public string Kind => LiveTopic.AppSetupKind;

    public async Task<LiveReading> ReadAsync(string id, long? after, int take, CancellationToken ct)
    {
        var state = await data.FindAsync(int.Parse(id, CultureInfo.InvariantCulture), ct).ConfigureAwait(false);

        return state == null ? null : new LiveReading(AppSetupProjection.Describe(state), [], [], AppSetupProjection.IsOver(state.Run.Status));
    }
}
