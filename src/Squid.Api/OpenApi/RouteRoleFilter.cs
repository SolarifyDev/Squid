using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Squid.Api.Routing;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Squid.Api.OpenApi;

/// <summary>
/// Marks every operation <c>x-squid-route-role: canonical | legacy</c>. A legacy operation that has a canonical successor is
/// <c>deprecated: true</c> and names the successor's operation id in <c>x-squid-successor</c>, so a client can prefer the canonical one.
/// </summary>
public sealed class RouteRoleFilter(IApiDescriptionGroupCollectionProvider descriptions) : IOperationFilter
{
    public const string RoleExtension = "x-squid-route-role";

    public const string SuccessorExtension = "x-squid-successor";

    public const string CanonicalRole = "canonical";

    public const string LegacyRole = "legacy";

    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        operation.Extensions[RoleExtension] = new OpenApiString(context.ApiDescription.IsCanonical() ? CanonicalRole : LegacyRole);

        if (context.ApiDescription.Metadata<LegacyRouteMetadata>() is not { } legacy) return;

        operation.Deprecated = true;

        if (FindSuccessor(legacy) is { } successor) operation.Extensions[SuccessorExtension] = new OpenApiString(successor.Metadata<CanonicalRouteMetadata>().OperationId);
    }

    private ApiDescription FindSuccessor(LegacyRouteMetadata legacy) => descriptions.ApiDescriptionGroups.Items.SelectMany(g => g.Items).FirstOrDefault(d => d.IsCanonical() && IsSuccessorRoute(d, legacy));

    private static bool IsSuccessorRoute(ApiDescription description, LegacyRouteMetadata legacy) => string.Equals(description.HttpMethod, legacy.SuccessorHttpMethod, StringComparison.OrdinalIgnoreCase) && description.RouteTemplate() == legacy.SuccessorTemplate;
}
