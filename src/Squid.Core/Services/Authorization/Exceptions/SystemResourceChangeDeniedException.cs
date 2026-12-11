using Squid.Message.Enums;

namespace Squid.Core.Services.Authorization.Exceptions;

/// <summary>The message changes a system resource (a system team, or a role assignment of one) and the caller holds the permission only in a space.</summary>
public sealed class SystemResourceChangeDeniedException(Permission permission) : PermissionDeniedException(permission, $"Changing a resource shared by every space, such as a system team, requires {permission} granted at system level")
{
}
