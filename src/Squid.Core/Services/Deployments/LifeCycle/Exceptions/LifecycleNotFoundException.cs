using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Deployments.LifeCycle.Exceptions;

/// <summary>Thrown when a lifecycle does not exist (in the request's space, where the lookup is space-bound).</summary>
public sealed class LifecycleNotFoundException : InvalidOperationException, IResourceNotFoundException
{
    /// <summary>What an update of a missing lifecycle has always answered on the legacy route: the null entity it went on to save.</summary>
    public const string LegacyUpdateMessage = "Value cannot be null. (Parameter 'entity')";

    public LifecycleNotFoundException(int lifecycleId) : this(lifecycleId, $"Lifecycle {lifecycleId} not found")
    {
    }

    private LifecycleNotFoundException(int lifecycleId, string message) : base(message)
    {
        LifecycleId = lifecycleId;
    }

    public int LifecycleId { get; }

    /// <summary>The not-found of an update, carrying <see cref="LegacyUpdateMessage"/> so the legacy route answers exactly as before.</summary>
    public static LifecycleNotFoundException OnUpdate(int lifecycleId) => new(lifecycleId, LegacyUpdateMessage);
}
