using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Squid.Api.OpenApi;

/// <summary>
/// <c>x-squid-space</c>: whether the bound message works inside a space (<see cref="ISpaceScoped"/>), the space then being sent in the
/// <see cref="HeaderName"/> header, which is added as a parameter. The header is required when a permission of the message applies only inside
/// a space; otherwise the operation also works without one. Absent when the action builds its message itself.
/// </summary>
public sealed class SpaceScopeFilter : IOperationFilter
{
    public const string Extension = "x-squid-space";

    public const string HeaderName = "X-Space-Id";

    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        var messages = context.ApiDescription.BoundMessageTypes();

        if (messages.Count == 0) return;

        var scoped = messages.Any(m => typeof(ISpaceScoped).IsAssignableFrom(m));
        var required = scoped && context.ApiDescription.RequiredPermissions().Any(p => p.GetScope() == PermissionScope.SpaceOnly);

        operation.Extensions[Extension] = Describe(scoped, required);

        if (scoped) operation.Parameters.Add(HeaderParameter(required));
    }

    private static OpenApiObject Describe(bool scoped, bool required) => scoped ? new OpenApiObject { ["scoped"] = new OpenApiBoolean(true), ["header"] = new OpenApiString(HeaderName), ["required"] = new OpenApiBoolean(required) } : new OpenApiObject { ["scoped"] = new OpenApiBoolean(false) };

    private static OpenApiParameter HeaderParameter(bool required) => new() { Name = HeaderName, In = ParameterLocation.Header, Required = required, Description = "The id of the space the operation works in.", Schema = new OpenApiSchema { Type = "integer", Format = "int32" } };
}
