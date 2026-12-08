using Squid.Message.Response;
using Squid.Message.Models.Deployments.Release;

namespace Squid.Message.Events.Deployments.Release;

public class ReleaseCreatedEvent : IEvent
{
    public ReleaseDto Release { get; set; }

    /// <summary>Package steps the release stores no version for (no version was found and the caller is not an AI agent); null when none.</summary>
    public IReadOnlyList<SquidWarning> Warnings { get; set; }
}