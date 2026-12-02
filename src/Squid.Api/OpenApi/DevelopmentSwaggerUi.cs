using Microsoft.OpenApi.Models;

namespace Squid.Api.OpenApi;

/// <summary>
/// The Development Swagger UI's document keeps the single <c>Bearer</c> definition it always had (an <c>Authorization</c> header the user
/// types <c>Bearer &lt;token&gt;</c> into, required by every operation), so its Authorize dialog works exactly as before. The schemes that match
/// reality (<see cref="OpenApiSecuritySchemes"/>) are what the served documents carry.
/// </summary>
public static class DevelopmentSwaggerUi
{
    public const string BearerDefinition = "Bearer";

    public static void KeepBearerPrompt(OpenApiDocument document)
    {
        document.Components.SecuritySchemes = new Dictionary<string, OpenApiSecurityScheme> { [BearerDefinition] = BearerScheme() };
        document.SecurityRequirements = [OpenApiSecuritySchemes.Requirement(BearerDefinition)];

        foreach (var operation in document.Paths.Values.SelectMany(p => p.Operations.Values)) operation.Security = new List<OpenApiSecurityRequirement>();
    }

    private static OpenApiSecurityScheme BearerScheme() => new()
    {
        Description = @"JWT Authorization header using the Bearer scheme. \r\n\r\n
                      Enter 'Bearer' [space] and then your token in the text input below.
                      \r\n\r\nExample: 'Bearer 12345abcdef'",
        Name = "Authorization",
        In = ParameterLocation.Header,
        Type = SecuritySchemeType.ApiKey,
        Scheme = "Bearer"
    };
}
