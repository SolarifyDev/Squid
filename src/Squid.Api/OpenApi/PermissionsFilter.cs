using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Squid.Message.Enums;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Squid.Api.OpenApi;

/// <summary>
/// <c>x-squid-permissions</c>: every permission the Mediator pipe demands of the message the action binds (its <c>[RequiresPermission]</c>
/// attributes), each with its scope. Empty when the message demands none; absent when the action builds its message itself, since then the
/// permissions cannot be read off the request.
/// </summary>
public sealed class PermissionsFilter : IOperationFilter
{
    public const string Extension = "x-squid-permissions";

    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (context.ApiDescription.BoundMessageTypes().Count == 0) return;

        var permissions = new OpenApiArray();

        permissions.AddRange(context.ApiDescription.RequiredPermissions().Select(Describe));

        operation.Extensions[Extension] = permissions;
    }

    private static IOpenApiAny Describe(Permission permission) => new OpenApiObject { ["name"] = new OpenApiString(permission.ToString()), ["scope"] = new OpenApiString(permission.GetScope().ToString()) };
}
