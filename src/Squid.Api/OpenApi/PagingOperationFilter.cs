using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Squid.Message.Requests;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Squid.Api.OpenApi;

/// <summary><c>x-squid-paged: true</c> on an operation whose bound message is a <see cref="PagedRequest"/>, with its skip and take parameters described.</summary>
public sealed class PagingOperationFilter : IOperationFilter
{
    public const string Extension = "x-squid-paged";

    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (!context.ApiDescription.BoundMessageTypes().Any(t => typeof(PagedRequest).IsAssignableFrom(t))) return;

        operation.Extensions[Extension] = new OpenApiBoolean(true);

        foreach (var parameter in operation.Parameters.Where(p => p.Schema != null && PagingSchema.IsPagingMember(p.Name))) PagingSchema.Describe(parameter.Name, parameter.Schema);
    }
}
