using Microsoft.OpenApi.Models;
using Squid.Api.Routing;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Squid.Api.OpenApi;

/// <summary>
/// A canonical create (<see cref="CanonicalRouteAttribute.CreatedAt"/>) answers success with 201 and a <c>Location</c> instead of 200
/// (<see cref="CreatedRule"/>), so its declared 200 response is described as that 201. Every other operation is left as declared.
/// </summary>
public sealed class CreatedResponseFilter : IOperationFilter
{
    private static readonly string Ok = StatusCodes.Status200OK.ToString();

    private static readonly string Created = StatusCodes.Status201Created.ToString();

    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (context.ApiDescription.Metadata<CanonicalRouteMetadata>()?.CreatedAtTemplate == null || !operation.Responses.Remove(Ok, out var success)) return;

        success.Description = "Created";
        success.Headers[CreatedRule.LocationHeader] = new OpenApiHeader { Schema = new OpenApiSchema { Type = "string" } };

        operation.Responses[Created] = success;
    }
}
