using Squid.Message.Models.Deployments.Process;
using Squid.Message.Response;

namespace Squid.Message.Events.Deployments.Step;

public class DeploymentStepCreatedEvent : IEvent
{
    public DeploymentStepDto Data { get; set; }

    /// <summary>What the step's actions do not match in their types' specs; null when nothing.</summary>
    public IReadOnlyList<SquidWarning> Warnings { get; set; }
}

