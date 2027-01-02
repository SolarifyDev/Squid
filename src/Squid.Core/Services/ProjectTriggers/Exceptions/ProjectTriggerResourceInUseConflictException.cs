using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.ProjectTriggers.Exceptions;

public sealed class ProjectTriggerResourceInUseConflictException(string message)
    : InvalidOperationException(message), IResourceConflictException;
