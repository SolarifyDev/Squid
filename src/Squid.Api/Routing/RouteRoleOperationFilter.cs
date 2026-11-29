using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Squid.Api.Routing;

/// <summary>OpenAPI: a canonical operation gets its stable operation id; a legacy operation gets its own id (suffixed <c>_Legacy</c>) and <c>deprecated: true</c>.</summary>
public sealed class RouteRoleOperationFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        var metadata = context.ApiDescription.ActionDescriptor.EndpointMetadata;

        if (metadata.OfType<CanonicalRouteMetadata>().FirstOrDefault() is { } canonical) operation.OperationId = canonical.OperationId;

        if (metadata.OfType<LegacyRouteMetadata>().FirstOrDefault() is not { } legacy) return;

        operation.OperationId = legacy.OperationId;
        operation.Deprecated = true;
    }
}
