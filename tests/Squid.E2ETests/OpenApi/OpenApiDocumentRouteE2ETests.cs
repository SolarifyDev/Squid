using System.Net;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Squid.Api.OpenApi;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.OpenApi;

/// <summary>The production host does not register the custom OpenAPI document routes.</summary>
[Trait("Category", "E2E")]
public class OpenApiDocumentRouteE2ETests : IClassFixture<ApiHostE2EFixture<OpenApiDocumentRouteE2ETests>>
{
    private readonly ApiHostE2EFixture<OpenApiDocumentRouteE2ETests> _fixture;

    public OpenApiDocumentRouteE2ETests(ApiHostE2EFixture<OpenApiDocumentRouteE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public void OpenApiDocumentRoute_IsNotRegistered()
    {
        var routes = _fixture.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Select(e => e.RoutePattern.RawText)
            .ToArray();

        routes.ShouldNotContain(OpenApiDocuments.RoutePattern);
    }

    [Fact]
    public void EachDocument_HasItsOwnTag()
    {
        var cache = _fixture.Services.GetRequiredService<OpenApiDocumentCache>();

        cache.Get(OpenApiDocuments.Full).ETag.ShouldNotBe(cache.Get(OpenApiDocuments.Canonical).ETag);
    }

    [Theory]
    [InlineData("/api/openapi/v1.json")]
    [InlineData("/api/openapi/v2.json")]
    [InlineData("/api/openapi/v9.json")]
    [InlineData("/swagger/index.html")]
    [InlineData("/swagger/v1/swagger.json")]
    public async Task DocumentationRequest_ReturnsNotFound(string path)
    {
        using var response = await _fixture.Client.SendAsync(OpenApiHttp.Get(path, jwt: _fixture.Credentials.Jwt));

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound, $"GET {path}");
    }
}
