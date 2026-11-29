using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Squid.Api.Routing;

/// <summary>OpenAPI: a canonical operation gets its stable operation id; a legacy operation that has a canonical successor is marked <c>deprecated: true</c>.</summary>
public sealed class RouteRoleOperationFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        var metadata = context.ApiDescription.ActionDescriptor.EndpointMetadata;

        if (metadata.OfType<CanonicalRouteMetadata>().FirstOrDefault() is { } canonical) operation.OperationId = canonical.OperationId;

        if (metadata.OfType<LegacyRouteMetadata>().Any()) operation.Deprecated = true;
    }
}
