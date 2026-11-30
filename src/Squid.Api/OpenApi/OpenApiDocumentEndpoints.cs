using Microsoft.Extensions.DependencyInjection;

namespace Squid.Api.OpenApi;

/// <summary>
/// Serves <see cref="OpenApiDocuments.Names"/> at <see cref="OpenApiDocuments.RoutePattern"/> through endpoint routing, in every environment,
/// to a signed-in caller (JWT or API key) whatever their permissions; anyone else gets the authentication challenge.
/// </summary>
public static class OpenApiDocumentEndpoints
{
    public static IEndpointConventionBuilder MapOpenApiDocuments(this IEndpointRouteBuilder endpoints) => endpoints.MapGet(OpenApiDocuments.RoutePattern, ServeAsync).RequireAuthorization();

    private static Task ServeAsync(HttpContext context)
    {
        var documentName = context.GetRouteValue(OpenApiDocuments.DocumentNameRouteValue) as string;

        if (!OpenApiDocuments.Names.Contains(documentName)) return NotFound(context.Response);

        var payload = context.RequestServices.GetRequiredService<OpenApiDocumentCache>().Get(documentName);

        return OpenApiDocumentResponse.WriteAsync(context, payload);
    }

    private static Task NotFound(HttpResponse response)
    {
        response.StatusCode = StatusCodes.Status404NotFound;

        return Task.CompletedTask;
    }
}
