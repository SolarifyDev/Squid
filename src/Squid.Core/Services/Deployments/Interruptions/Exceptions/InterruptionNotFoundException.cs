using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Deployments.Interruptions.Exceptions;

public sealed class InterruptionNotFoundException : InvalidOperationException, IResourceNotFoundException
{
    public int InterruptionId { get; }

    public InterruptionNotFoundException(int interruptionId) : base($"DeploymentInterruption {interruptionId} not found")
    {
        InterruptionId = interruptionId;
    }
}
