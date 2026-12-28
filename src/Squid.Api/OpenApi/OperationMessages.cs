using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Squid.Core.Services.Messaging;
using Squid.Message.Attributes;
using Squid.Message.Contracts;
using Squid.Message.Enums;

namespace Squid.Api.OpenApi;

/// <summary>The Mediator message an operation sends, and whether it was bound from the request or derived from its success response type.</summary>
public sealed record OperationMessage(Type Type, bool Derived)
{
    public const string BoundSource = "bound";

    public const string HandlerSource = "handler";

    public string Source => Derived ? HandlerSource : BoundSource;

    public string Summary => MessageMetadata.SummaryOf(Type);

    public ChangeRisk? Risk => MessageMetadata.RiskOf(Type);

    /// <summary>Whether the message works inside a space (<see cref="ISpaceScoped"/>).</summary>
    public bool IsSpaceScoped => typeof(ISpaceScoped).IsAssignableFrom(Type);

    /// <summary>Whether it only works inside a space: it is space-scoped and a permission it needs applies only inside a space.</summary>
    public bool RequiresSpace => IsSpaceScoped && RequiredPermissions.Any(p => p.GetScope() == PermissionScope.SpaceOnly);

    public IReadOnlyList<Permission> RequiredPermissions => Type.GetCustomAttributes<RequiresPermissionAttribute>(true).Select(a => a.Permission).Distinct().ToList();

    public Permission? RunbookContextPermissionFor(Permission permission) => Type.GetCustomAttributes<RequiresPermissionAttribute>(true)
        .Where(a => a.Permission == permission && a.InRunbookContext != a.Permission)
        .Select(a => (Permission?)a.InRunbookContext)
        .FirstOrDefault();

    /// <summary>The permissions the pipe waives when a user-scoped message is about the caller (<c>[RequiresPermission(..., UnlessSelf = true)]</c> on an <see cref="IUserScoped"/> message).</summary>
    public IReadOnlyList<Permission> WaivedForSelf => typeof(IUserScoped).IsAssignableFrom(Type) ? RequiredPermissions.Where(IsWaivedForSelf).ToList() : [];

    /// <summary>The field that, when it is set, waives the permission (<c>[RequiresPermission(..., UnlessNamed = ...)]</c>), as requests spell it; null when none does.</summary>
    public string UnlessNamed(Permission permission)
    {
        var declared = Type.GetCustomAttributes<RequiresPermissionAttribute>(true).Where(a => a.Permission == permission).Select(a => a.UnlessNamed).Distinct().ToList();

        return declared is [{ } property] ? JsonNamingPolicy.CamelCase.ConvertName(property) : null;
    }

    // A permission declared more than once is waived only when every declaration says so.
    private bool IsWaivedForSelf(Permission permission) => Type.GetCustomAttributes<RequiresPermissionAttribute>(true).Where(a => a.Permission == permission).All(a => a.UnlessSelf);
}

/// <summary>
/// Resolves the message of an operation: the one message the action binds; otherwise, for an action that builds its message itself, the one
/// message whose handler produces the action's declared success response type (<see cref="MediatorMessageCatalog"/>). Null when neither is unambiguous.
/// </summary>
public sealed class OperationMessages(MediatorMessageCatalog catalog)
{
    public OperationMessage Resolve(ApiDescription description)
    {
        var bound = description.BoundMessageTypes();

        if (bound.Count > 0) return bound.Count == 1 ? new OperationMessage(bound[0], false) : null;

        var derived = catalog.MessageProducing(description.SuccessResponseType());

        return derived == null ? null : new OperationMessage(derived, true);
    }
}
