using Mediator.Net.Contracts;
using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Squid.Api.OpenApi;

/// <summary>
/// A message bound from the query string that has no input of its own (<c>[FromQuery] GetAgentContextRequest request</c>) publishes no parameter:
/// the API explorer would otherwise list the message itself as a query parameter named after the action's argument, which no client can send.
/// A message with properties is listed property by property and is left alone.
/// </summary>
public sealed class EmptyMessageParameterFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        var unflattened = context.ApiDescription.ParameterDescriptions.Where(p => p.Type != null && typeof(IMessage).IsAssignableFrom(p.Type)).Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (unflattened.Count == 0) return;

        foreach (var parameter in operation.Parameters.Where(p => unflattened.Contains(p.Name)).ToList()) operation.Parameters.Remove(parameter);
    }
}
