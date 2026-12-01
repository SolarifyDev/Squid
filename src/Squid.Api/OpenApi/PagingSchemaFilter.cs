using Microsoft.OpenApi.Models;
using Squid.Message.Requests;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Squid.Api.OpenApi;

/// <summary>Describes skip and take on the schema of every <see cref="PagedRequest"/>, for the operations that take it in the body.</summary>
public sealed class PagingSchemaFilter : ISchemaFilter
{
    public void Apply(OpenApiSchema schema, SchemaFilterContext context)
    {
        if (!typeof(PagedRequest).IsAssignableFrom(context.Type) || schema.Properties == null) return;

        foreach (var (name, property) in schema.Properties.Where(p => PagingSchema.IsPagingMember(p.Key))) PagingSchema.Describe(name, property);
    }
}
