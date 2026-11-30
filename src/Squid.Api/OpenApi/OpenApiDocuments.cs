using Microsoft.AspNetCore.Mvc.ApiExplorer;
using Microsoft.OpenApi.Models;

namespace Squid.Api.OpenApi;

/// <summary>
/// The OpenAPI documents the API describes itself with. <see cref="Full"/> holds every operation, legacy and canonical (the document the
/// Development Swagger UI shows); <see cref="Canonical"/> holds only the canonical <c>api/v2</c> operations, the ones a new client should
/// search and call. Both are served to signed-in callers at <see cref="RoutePattern"/>.
/// </summary>
public static class OpenApiDocuments
{
    public const string Full = "v1";

    public const string Canonical = "v2";

    public const string RoutePattern = "api/openapi/{documentName}.json";

    public const string DocumentNameRouteValue = "documentName";

    public static readonly IReadOnlyList<string> Names = [Full, Canonical];

    private const string Description =
        "Authenticate with a JWT (bearerAuth) or an API key in the X-API-KEY header (apiKeyAuth). " +
        "x-squid-route-role tells canonical operations (api/v2, the HTTP status is the envelope code) from legacy ones (handled errors answer HTTP 200, read the envelope code); " +
        "a legacy operation with a canonical successor is deprecated and names it in x-squid-successor. " +
        "x-squid-message names the Mediator message the operation sends, bound from the request or derived from the handler of its response type; " +
        "x-squid-permissions lists every permission that message needs (absent when the message is unknown); " +
        "x-squid-space says whether the operation works inside a space, sent in the X-Space-Id header; " +
        "x-squid-paged marks lists paged with skip and take. Integer enums name their members in x-enum-varnames.";

    public static OpenApiInfo Info(string documentName) => new() { Title = documentName == Full ? "Squid Api" : "Squid Api (canonical)", Version = documentName, Description = Description };

    public static bool Includes(string documentName, ApiDescription description) => documentName == Full || (documentName == Canonical && description.IsCanonical());
}
