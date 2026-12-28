using Squid.Message.Enums;

namespace Squid.Message.Attributes;

[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
public class RequiresPermissionAttribute(Permission permission) : Attribute
{
    public Permission Permission { get; } = permission;

    /// <summary>The permission used by a shared process message when it carries an explicit Runbook context.</summary>
    public Permission InRunbookContext { get; set; } = permission;

    public Permission ForMessage(object message) => ForMessage(message, deferredRunbookContext: false);

    public Permission ForMessage(object message, bool deferredRunbookContext) =>
        message is Contracts.IRunbookProcessScoped scoped && (scoped.RunbookId > 0 || deferredRunbookContext)
            ? InRunbookContext
            : Permission;

    /// <summary>
    /// When true on an <see cref="Contracts.IUserScoped"/> message, a caller acting on their own resources needs no permission; acting on
    /// another user's needs <see cref="Permission"/>. On any other message the permission is always required.
    /// </summary>
    public bool UnlessSelf { get; set; }

    /// <summary>
    /// The property that names what the message changes, on a message that makes something new when it names nothing: with an id in it the permission to make one is not asked for. The property is a
    /// <see cref="ResourceScopeAttribute"/> id, so the other permissions are asked for on what it names, and the message must never make anything when it is set.
    /// </summary>
    public string UnlessNamed { get; set; }

    /// <summary>When true, only a role gives the permission: being a member of the space an open project is open to is not enough, because the answer tells more than the project, its releases and where they run.</summary>
    public bool ThroughRoleOnly { get; set; }
}
