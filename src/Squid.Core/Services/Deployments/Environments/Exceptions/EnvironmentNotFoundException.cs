using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Deployments.Environments.Exceptions;

/// <summary>Thrown when an environment does not exist (in the request's space, where the lookup is space-bound). Its message is the one legacy routes have always answered with.</summary>
public sealed class EnvironmentNotFoundException(int environmentId) : InvalidOperationException("Environment not found"), IResourceNotFoundException
{
    public int EnvironmentId { get; } = environmentId;
}
