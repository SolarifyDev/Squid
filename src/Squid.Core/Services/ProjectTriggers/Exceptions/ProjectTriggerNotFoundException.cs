using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.ProjectTriggers.Exceptions;

public sealed class ProjectTriggerNotFoundException : InvalidOperationException, IResourceNotFoundException
{
    public ProjectTriggerNotFoundException()
        : base("The requested project trigger or project was not found.")
    {
    }
}
