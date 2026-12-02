using Microsoft.OpenApi.Any;
using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Squid.Api.OpenApi;

/// <summary>
/// <c>x-squid-message</c>: the Mediator message the operation sends and how it is known — <c>bound</c> from the request, or derived from the
/// <c>handler</c> that produces the action's 200 response type. Absent when the message is unknown (<see cref="OperationMessages"/>).
/// </summary>
public sealed class MessageFilter(OperationMessages messages) : IOperationFilter
{
    public const string Extension = "x-squid-message";

    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (messages.Resolve(context.ApiDescription) is not { } message) return;

        operation.Extensions[Extension] = new OpenApiObject { ["name"] = new OpenApiString(message.Type.Name), ["source"] = new OpenApiString(message.Source) };
    }
}
