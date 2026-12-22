using System.Net;
using Shouldly;
using Squid.Api.OpenApi;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.OpenApi;

/// <summary>The Development host does not publish Swagger UI, Swagger JSON, or OpenAPI documents.</summary>
[Trait("Category", "E2E")]
public class DevelopmentSwaggerE2ETests : IClassFixture<DevelopmentApiHostE2EFixture<DevelopmentSwaggerE2ETests>>
{
    private readonly DevelopmentApiHostE2EFixture<DevelopmentSwaggerE2ETests> _fixture;

    public DevelopmentSwaggerE2ETests(DevelopmentApiHostE2EFixture<DevelopmentSwaggerE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Theory]
    [InlineData("/swagger/index.html")]
    [InlineData("/swagger/index.js")]
    [InlineData("/swagger/v1/swagger.json")]
    [InlineData("/api/openapi/v1.json")]
    [InlineData("/api/openapi/v2.json")]
    public async Task DocumentationEndpoints_AreNotPublished(string path)
    {
        using var response = await _fixture.Client.SendAsync(OpenApiHttp.Get(path, jwt: _fixture.Credentials.Jwt));

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound, $"GET {path} must stay unavailable in Development");
    }

    [Fact]
    public async Task GeneratedDocument_CarriesTheRealSchemes()
    {
        var document = OpenApiHttp.Parse(await OpenApiHttp.ReadDocumentJsonAsync(_fixture, OpenApiDocuments.Full)).Document;

        document.Components.SecuritySchemes.Keys.ShouldBe([OpenApiSecuritySchemes.BearerAuth, OpenApiSecuritySchemes.ApiKeyAuth], ignoreOrder: true);
    }
}
