using Microsoft.OpenApi.Models;
using Squid.Api.Authentication.ApiKey;

namespace Squid.Api.OpenApi;

/// <summary>The two ways a caller signs in, as OpenAPI security schemes: a JWT bearer token, or an API key in the <c>X-API-KEY</c> header.</summary>
public static class OpenApiSecuritySchemes
{
    public const string BearerAuth = "bearerAuth";

    public const string ApiKeyAuth = "apiKeyAuth";

    public static OpenApiSecurityScheme Bearer() => new() { Type = SecuritySchemeType.Http, Scheme = "bearer", BearerFormat = "JWT", Description = "A JWT from the sign-in endpoint, sent as 'Authorization: Bearer <token>'." };

    public static OpenApiSecurityScheme ApiKey() => new() { Type = SecuritySchemeType.ApiKey, In = ParameterLocation.Header, Name = ApiKeyAuthenticationHandler.HeaderName, Description = "An API key of the calling user." };

    /// <summary>Either scheme signs the caller in: two alternative requirements.</summary>
    public static List<OpenApiSecurityRequirement> EitherScheme() => [Requirement(BearerAuth), Requirement(ApiKeyAuth)];

    public static OpenApiSecurityRequirement Requirement(string schemeId) => new() { [new OpenApiSecurityScheme { Reference = new OpenApiReference { Type = ReferenceType.SecurityScheme, Id = schemeId } }] = new List<string>() };
}
