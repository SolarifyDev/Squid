using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Squid.Message.Enums;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Squid.Api.OpenApi;

/// <summary>
/// <c>x-squid-permissions</c>: every permission the Mediator pipe demands of the operation's message (its <c>[RequiresPermission]</c>
/// attributes), each with its scope. Empty when the message demands none; absent when the message is unknown (<see cref="OperationMessages"/>).
/// </summary>
public sealed class PermissionsFilter(OperationMessages messages) : IOperationFilter
{
    public const string Extension = "x-squid-permissions";

    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (messages.Resolve(context.ApiDescription) is not { } message) return;

        var permissions = new OpenApiArray();

        permissions.AddRange(message.RequiredPermissions.Select(Describe));

        operation.Extensions[Extension] = permissions;
    }

    private static IOpenApiAny Describe(Permission permission) => new OpenApiObject { ["name"] = new OpenApiString(permission.ToString()), ["scope"] = new OpenApiString(permission.GetScope().ToString()) };
}
