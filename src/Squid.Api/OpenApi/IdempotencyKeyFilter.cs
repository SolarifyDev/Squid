using Mediator.Net.Contracts;
using Microsoft.OpenApi.Models;
using Squid.Core.Services.Idempotency;
using Squid.Message.Attributes;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Squid.Api.OpenApi;

/// <summary>
/// Documents the optional <see cref="IdempotencyHeaders.Key"/> header on every operation whose message is a command: a retry with the same key and
/// the same request runs once and answers the same response. Reads take no key. Absent when the message is unknown (<see cref="OperationMessages"/>).
/// </summary>
public sealed class IdempotencyKeyFilter(OperationMessages messages) : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (messages.Resolve(context.ApiDescription) is not { } message
            || !typeof(ICommand).IsAssignableFrom(message.Type)
            || message.Type.IsDefined(typeof(NoIdempotencyAttribute), inherit: false))
        {
            return;
        }

        operation.Parameters.Add(HeaderParameter());
    }

    private static OpenApiParameter HeaderParameter() => new() { Name = IdempotencyHeaders.Key, In = ParameterLocation.Header, Required = false, Description = IdempotencyHeaders.KeyDescription, Schema = new OpenApiSchema { Type = "string", MinLength = 1, MaxLength = IdempotencyHeaders.MaxKeyLength, Pattern = IdempotencyHeaders.KeyPattern } };
}
