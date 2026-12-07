using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.ProjectTriggers.Exceptions;

public sealed class ProjectTriggerRevisionConflictException : InvalidOperationException, IResourceConflictException
{
    public ProjectTriggerRevisionConflictException()
        : base("The trigger has changed. Refresh it and retry the operation.")
    {
    }
}
