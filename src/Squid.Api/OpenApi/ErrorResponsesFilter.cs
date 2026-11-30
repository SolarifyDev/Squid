using Microsoft.AspNetCore.WebUtilities;
using Microsoft.OpenApi.Models;
using Squid.Message.Response;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Squid.Api.OpenApi;

/// <summary>
/// A canonical operation answers a handled error with the real HTTP status and the <see cref="SquidResponse"/> envelope, so its 4xx responses
/// reference that one envelope schema. A legacy operation answers handled errors with HTTP 200 and the status in the envelope's <c>code</c>,
/// which its 200 response already describes.
/// </summary>
public sealed class ErrorResponsesFilter : IOperationFilter
{
    public static readonly IReadOnlyList<int> CanonicalErrorStatuses = [StatusCodes.Status400BadRequest, StatusCodes.Status401Unauthorized, StatusCodes.Status403Forbidden, StatusCodes.Status404NotFound, StatusCodes.Status409Conflict];

    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (!context.ApiDescription.IsCanonical()) return;

        var envelope = context.SchemaGenerator.GenerateSchema(typeof(SquidResponse), context.SchemaRepository);

        foreach (var status in CanonicalErrorStatuses) operation.Responses.TryAdd(status.ToString(), ErrorResponse(status, envelope));
    }

    private static OpenApiResponse ErrorResponse(int status, OpenApiSchema envelope) => new() { Description = Describe(status), Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = new() { Schema = envelope } } };

    private static string Describe(int status) => status == StatusCodes.Status401Unauthorized ? $"{ReasonPhrases.GetReasonPhrase(status)} (no body when the caller is not signed in)" : ReasonPhrases.GetReasonPhrase(status);
}
