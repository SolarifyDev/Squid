using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Authorization.Exceptions;

/// <summary>Nobody would be left who decides who gets into the project.</summary>
public sealed class LastProjectOwnerException(int projectId) : InvalidOperationException("This is the last owner of the project. Give somebody else the owner role in every environment first."), IResourceConflictException
{
    public int ProjectId { get; } = projectId;
}

/// <summary>The person or team holds this role on the project already, so there is a role to change rather than one to give.</summary>
public sealed class ProjectRoleAlreadyHeldException(string holderName, string roleName) : InvalidOperationException($"{holderName} already has the role {roleName} on this project. Change that role instead."), IResourceConflictException
{
    public string HolderName { get; } = holderName;
}

/// <summary>The role reaches further than one project, so it cannot be held on one.</summary>
public sealed class RoleNotForProjectsException(string roleName) : InvalidOperationException($"The role {roleName} is not one for a single project. Choose another role.")
{
    public string RoleName { get; } = roleName;
}
