using System.Net;
using Shouldly;
using Squid.Api.OpenApi;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.OpenApi;

/// <summary>
/// High fidelity: the real API host (Program host builder + Startup) with <c>Swagger:Enabled=true</c> on a TestServer over real Postgres and
/// Redis. The Swagger UI and its document stay anonymous and keep their single <c>Bearer</c> prompt, while the served documents
/// still require a signed-in caller and carry the real schemes.
/// </summary>
[Trait("Category", "E2E")]
public class DevelopmentSwaggerE2ETests : IClassFixture<SwaggerEnabledApiHostE2EFixture<DevelopmentSwaggerE2ETests>>
{
    private const string SwaggerJsonPath = "/swagger/v1/swagger.json";

    private readonly SwaggerEnabledApiHostE2EFixture<DevelopmentSwaggerE2ETests> _fixture;

    public DevelopmentSwaggerE2ETests(SwaggerEnabledApiHostE2EFixture<DevelopmentSwaggerE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Theory]
    [InlineData("/swagger/index.html", "swagger-ui")]
    [InlineData("/swagger/index.js", SwaggerJsonPath)]
    public async Task SwaggerUi_LoadsAnonymously_PointingAtTheV1Document(string path, string expectedContent)
    {
        using var response = await _fixture.Client.SendAsync(OpenApiHttp.Get(path));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).ShouldContain(expectedContent);
    }

    [Fact]
    public async Task SwaggerJson_IsAnonymous_ListsEveryOperation_AndKeepsTheSingleBearerPrompt()
    {
        using var response = await _fixture.Client.SendAsync(OpenApiHttp.Get(SwaggerJsonPath));
        var (document, _) = OpenApiHttp.Parse(await response.Content.ReadAsStringAsync());
        var served = OpenApiHttp.Parse(await OpenApiHttp.ReadDocumentJsonAsync(_fixture, OpenApiDocuments.Full)).Document;

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Headers.ETag.ShouldBeNull();
        document.Paths.Keys.ShouldBe(served.Paths.Keys, ignoreOrder: true);
        document.Components.SecuritySchemes.Keys.ShouldBe([DevelopmentSwaggerUi.BearerDefinition]);
        document.SecurityRequirements.SelectMany(r => r.Keys).Select(s => s.Reference.Id).ShouldBe([DevelopmentSwaggerUi.BearerDefinition]);
        document.Paths.Values.SelectMany(p => p.Operations.Values).ShouldAllBe(o => o.Security.Count == 0);
    }

    [Fact]
    public async Task ServedDocument_StillRequiresSignIn_AndCarriesTheRealSchemes()
    {
        using var anonymous = await _fixture.Client.SendAsync(OpenApiHttp.Get(OpenApiHttp.DocumentPath(OpenApiDocuments.Full)));
        var served = OpenApiHttp.Parse(await OpenApiHttp.ReadDocumentJsonAsync(_fixture, OpenApiDocuments.Full)).Document;

        anonymous.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        served.Components.SecuritySchemes.Keys.ShouldBe([OpenApiSecuritySchemes.BearerAuth, OpenApiSecuritySchemes.ApiKeyAuth], ignoreOrder: true);
    }
}

[Trait("Category", "E2E")]
public class DevelopmentSwaggerDefaultHiddenE2ETests : IClassFixture<DevelopmentApiHostE2EFixture<DevelopmentSwaggerDefaultHiddenE2ETests>>
{
    private readonly DevelopmentApiHostE2EFixture<DevelopmentSwaggerDefaultHiddenE2ETests> _fixture;

    public DevelopmentSwaggerDefaultHiddenE2ETests(DevelopmentApiHostE2EFixture<DevelopmentSwaggerDefaultHiddenE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Theory]
    [InlineData("/swagger/v1/swagger.json")]
    [InlineData("/swagger/index.html")]
    public async Task Swagger_IsHiddenByDefault_EvenInDevelopment(string path)
    {
        using var response = await _fixture.Client.SendAsync(OpenApiHttp.Get(path, jwt: _fixture.Credentials.Jwt));

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound, $"GET {path} must not be served unless Swagger:Enabled is true");
    }
}
