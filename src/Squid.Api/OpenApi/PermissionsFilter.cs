using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Squid.Message.Enums;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Squid.Api.OpenApi;

/// <summary>
/// <c>x-squid-permissions</c>: every permission the Mediator pipe demands of the operation's message (its <c>[RequiresPermission]</c>
/// attributes), each with its scope, and <c>unlessSelf: true</c> on a permission the pipe waives when the request is about the caller's own
/// resources, or <c>unlessNamed</c> with the field that waives it when the request sets it. <c>inRunbookContext</c> names the permission used for a Runbook process.
/// Empty when the message demands none. Absent when the message is unknown (<see cref="OperationMessages"/>).
/// </summary>
public sealed class PermissionsFilter(OperationMessages messages) : IOperationFilter
{
    public const string Extension = "x-squid-permissions";

    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (messages.Resolve(context.ApiDescription) is not { } message) return;

        var permissions = new OpenApiArray();

        permissions.AddRange(message.RequiredPermissions.Select(p => Describe(p, message.WaivedForSelf.Contains(p), message.UnlessNamed(p), message.RunbookContextPermissionFor(p))));

        operation.Extensions[Extension] = permissions;
    }

    private static IOpenApiAny Describe(Permission permission, bool unlessSelf, string unlessNamed, Permission? inRunbookContext)
    {
        var described = new OpenApiObject { ["name"] = new OpenApiString(permission.ToString()), ["scope"] = new OpenApiString(permission.GetScope().ToString()) };

        if (unlessSelf) described["unlessSelf"] = new OpenApiBoolean(true);
        if (unlessNamed != null) described["unlessNamed"] = new OpenApiString(unlessNamed);
        if (inRunbookContext.HasValue) described["inRunbookContext"] = new OpenApiString(inRunbookContext.Value.ToString());

        return described;
    }
}
