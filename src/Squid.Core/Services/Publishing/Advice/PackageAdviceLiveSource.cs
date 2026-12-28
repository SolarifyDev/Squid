using System.Globalization;
using Squid.Core.Services.LiveEvents;
using Squid.Message.Enums.Publishing;
using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Advice;

/// <summary>A question about a package: only how far it is.</summary>
internal sealed class PackageAdviceLiveSource(IPackageAdviceDataProvider data) : ILiveSource
{
    public string Kind => LiveTopic.PackageAdviceKind;

    public async Task<LiveReading> ReadAsync(string id, long? after, int take, CancellationToken ct)
    {
        var advice = await data.FindAsync(int.Parse(id, CultureInfo.InvariantCulture), ct).ConfigureAwait(false);

        return advice == null ? null : new LiveReading(new PackageAdviceLiveStateDto(advice.Id, advice.Status, advice.ResultCode), [], [], advice.Status is PackageAdviceStatus.Done or PackageAdviceStatus.Failed);
    }
}
