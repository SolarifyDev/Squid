using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Squid.Api.OpenApi;

/// <summary>Gives every operation its stable id (<see cref="OpenApiOperationIds"/>).</summary>
public sealed class OperationIdFilter(IApiDescriptionGroupCollectionProvider descriptions) : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        operation.OperationId = OpenApiOperationIds.Of(context.ApiDescription, descriptions.ApiDescriptionGroups.Items.SelectMany(g => g.Items));
    }
}
