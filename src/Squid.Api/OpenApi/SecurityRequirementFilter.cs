using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Squid.Api.OpenApi;

/// <summary>Every operation requires a signed-in caller (JWT or API key), except one whose endpoint allows anonymous callers.</summary>
public sealed class SecurityRequirementFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (context.ApiDescription.IsAnonymous()) return;

        operation.Security = OpenApiSecuritySchemes.EitherScheme();
    }
}
