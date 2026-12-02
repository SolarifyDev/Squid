using Squid.Message.Response;
using Squid.Message.Attributes;
using Squid.Message.Enums;

namespace Squid.Message.Commands.DataStreamStorage;

/// <summary>
/// System-triggered sweep: removes the stored Halibut data streams of queued requests that were cancelled, timed out or never collected.
/// Not exposed via a controller.
/// </summary>
[MessageSummary("Delete stored data streams that no queued request will collect.")]
[ChangeRisk(ChangeRisk.High)]
public class SweepOrphanedDataStreamsCommand : ICommand
{
}

public class SweepOrphanedDataStreamsResponse : SquidResponse<SweepOrphanedDataStreamsResponseData>
{
}

public class SweepOrphanedDataStreamsResponseData
{
    public int Removed { get; set; }
}
