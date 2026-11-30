using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Squid.Api.OpenApi;

/// <summary>
/// <c>x-squid-space</c>: whether the operation's message works inside a space (<see cref="ISpaceScoped"/>), the space then being sent in the
/// <see cref="HeaderName"/> header, which is added as a parameter. The header is required when a permission of the message applies only inside
/// a space; otherwise the operation also works without one. Absent when the message is unknown (<see cref="OperationMessages"/>).
/// </summary>
public sealed class SpaceScopeFilter(OperationMessages messages) : IOperationFilter
{
    public const string Extension = "x-squid-space";

    public const string HeaderName = "X-Space-Id";

    public const string HeaderDescription = "The id of the space the operation works in.";

    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (messages.Resolve(context.ApiDescription) is not { } message) return;

        var scoped = typeof(ISpaceScoped).IsAssignableFrom(message.Type);
        var required = scoped && message.RequiredPermissions.Any(p => p.GetScope() == PermissionScope.SpaceOnly);

        operation.Extensions[Extension] = Describe(scoped, required);

        if (scoped) operation.Parameters.Add(HeaderParameter(required));
    }

    private static OpenApiObject Describe(bool scoped, bool required) => scoped ? new OpenApiObject { ["scoped"] = new OpenApiBoolean(true), ["header"] = new OpenApiString(HeaderName), ["required"] = new OpenApiBoolean(required) } : new OpenApiObject { ["scoped"] = new OpenApiBoolean(false) };

    private static OpenApiParameter HeaderParameter(bool required) => new() { Name = HeaderName, In = ParameterLocation.Header, Required = required, Description = HeaderDescription, Schema = new OpenApiSchema { Type = "integer", Format = "int32" } };
}
