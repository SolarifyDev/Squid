using Squid.Core.Services.DeploymentExecution.Exceptions;

namespace Squid.Core.Services.Publishing.Exceptions;

/// <summary>The lifecycle the release follows does not let it be deployed to the environment yet. A deployment validation failure, as publishing reports it.</summary>
public sealed class PublishEnvironmentNotAllowedException(int environmentId, string reason) : DeploymentValidationException($"The package cannot be deployed to environment {environmentId}: {reason}")
{
    public int EnvironmentId { get; } = environmentId;
}
