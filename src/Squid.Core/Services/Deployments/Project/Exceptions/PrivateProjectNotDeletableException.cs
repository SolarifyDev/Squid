using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Deployments.Project.Exceptions;

/// <summary>
/// A project's releases, deployments and events outlive it, and who may see them is decided by the project's access setting, which goes with
/// the project. Deleting a private project would show what it leaves to everyone in the space.
/// </summary>
public sealed class PrivateProjectNotDeletableException(string name) : InvalidOperationException($"Project '{name}' is private, and what it leaves behind would become visible to the whole space. Let it follow the access of its space first, then delete it."), IResourceConflictException
{
    public string Name { get; } = name;
}
