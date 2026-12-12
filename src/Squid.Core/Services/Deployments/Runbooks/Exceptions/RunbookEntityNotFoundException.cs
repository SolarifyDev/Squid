using Squid.Core.Services.DeploymentExecution.Exceptions;

namespace Squid.Core.Services.Deployments.Runbooks.Exceptions;

public sealed class RunbookEntityNotFoundException : DeploymentEntityNotFoundException
{
    public RunbookEntityNotFoundException(string entityType, object entityId) : base(entityType, entityId) { }

    public RunbookEntityNotFoundException(string entityType, object entityId, string detail) : base(entityType, entityId, detail) { }
}
