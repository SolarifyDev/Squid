using Squid.Message.Enums;

namespace Squid.Message.Attributes;

[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
public class RequiresPermissionAttribute(Permission permission) : Attribute
{
    public Permission Permission { get; } = permission;

    /// <summary>
    /// When true on an <see cref="Contracts.IUserScoped"/> message, a caller acting on their own resources needs no permission; acting on
    /// another user's needs <see cref="Permission"/>. On any other message the permission is always required.
    /// </summary>
    public bool UnlessSelf { get; set; }

    /// <summary>When true, only a role gives the permission: being a member of the space an open project is open to is not enough, because the answer tells more than the project, its releases and where they run.</summary>
    public bool ThroughRoleOnly { get; set; }
}
