using System.Net;
using Shouldly;
using Squid.Api.OpenApi;
using Squid.E2ETests.Infrastructure;
using Xunit;

namespace Squid.E2ETests.OpenApi;

/// <summary>
/// High fidelity: the real API host (Program host builder + Startup: authentication, authorization, endpoint routing) in the Production
/// environment on a TestServer over a real, isolated Postgres database and real Redis (the API-key handler's cache). The caller is a fresh user
/// with no role, so a 200 proves the document needs a signed-in caller and no permission.
/// </summary>
[Trait("Category", "E2E")]
public class OpenApiDocumentRouteE2ETests : IClassFixture<ApiHostE2EFixture<OpenApiDocumentRouteE2ETests>>
{
    private readonly ApiHostE2EFixture<OpenApiDocumentRouteE2ETests> _fixture;

    public OpenApiDocumentRouteE2ETests(ApiHostE2EFixture<OpenApiDocumentRouteE2ETests> fixture)
    {
        _fixture = fixture;
    }

    public enum Credential
    {
        None,
        Jwt,
        ApiKey,
        UnknownApiKey
    }

    [Theory]
    [InlineData(OpenApiDocuments.Full, Credential.None, HttpStatusCode.Unauthorized)]
    [InlineData(OpenApiDocuments.Full, Credential.UnknownApiKey, HttpStatusCode.Unauthorized)]
    [InlineData(OpenApiDocuments.Full, Credential.Jwt, HttpStatusCode.OK)]
    [InlineData(OpenApiDocuments.Full, Credential.ApiKey, HttpStatusCode.OK)]
    [InlineData(OpenApiDocuments.Canonical, Credential.None, HttpStatusCode.Unauthorized)]
    [InlineData(OpenApiDocuments.Canonical, Credential.Jwt, HttpStatusCode.OK)]
    [InlineData(OpenApiDocuments.Canonical, Credential.ApiKey, HttpStatusCode.OK)]
    public async Task Document_IsServedOnlyToASignedInCaller(string documentName, Credential credential, HttpStatusCode expected)
    {
        using var response = await _fixture.Client.SendAsync(Request(OpenApiHttp.DocumentPath(documentName), credential));
        var body = await response.Content.ReadAsStringAsync();

        response.StatusCode.ShouldBe(expected, $"GET {OpenApiHttp.DocumentPath(documentName)} as {credential}: {body}");

        if (expected != HttpStatusCode.OK) return;

        response.Content.Headers.ContentType!.MediaType.ShouldBe("application/json");
        response.Headers.ETag.ShouldNotBeNull();
        response.Headers.CacheControl!.Private.ShouldBeTrue();
        OpenApiHttp.Parse(body).Document.Paths.ShouldNotBeEmpty();
    }

    [Theory]
    [InlineData(OpenApiDocuments.Full)]
    [InlineData(OpenApiDocuments.Canonical)]
    public async Task IfNoneMatch_TheCurrentTag_Answers304WithoutABody(string documentName)
    {
        using var first = await _fixture.Client.SendAsync(Request(OpenApiHttp.DocumentPath(documentName), Credential.Jwt));
        var etag = first.Headers.ETag!.ToString();

        using var revalidated = await _fixture.Client.SendAsync(OpenApiHttp.Get(OpenApiHttp.DocumentPath(documentName), jwt: _fixture.Credentials.Jwt, ifNoneMatch: etag));

        revalidated.StatusCode.ShouldBe(HttpStatusCode.NotModified);
        revalidated.Headers.ETag!.ToString().ShouldBe(etag);
        (await revalidated.Content.ReadAsByteArrayAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task EachDocument_HasItsOwnTag()
    {
        using var full = await _fixture.Client.SendAsync(Request(OpenApiHttp.DocumentPath(OpenApiDocuments.Full), Credential.Jwt));
        using var canonical = await _fixture.Client.SendAsync(Request(OpenApiHttp.DocumentPath(OpenApiDocuments.Canonical), Credential.Jwt));

        full.Headers.ETag!.ToString().ShouldNotBe(canonical.Headers.ETag!.ToString());
    }

    [Fact]
    public async Task IfNoneMatch_AnotherTag_AnswersTheDocument()
    {
        using var response = await _fixture.Client.SendAsync(OpenApiHttp.Get(OpenApiHttp.DocumentPath(OpenApiDocuments.Full), jwt: _fixture.Credentials.Jwt, ifNoneMatch: "\"stale\""));

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task UnknownDocument_IsNotFound()
    {
        using var response = await _fixture.Client.SendAsync(Request(OpenApiHttp.DocumentPath("v9"), Credential.Jwt));

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Theory]
    [InlineData("/swagger/v1/swagger.json")]
    [InlineData("/swagger/index.html")]
    public async Task DevelopmentSwagger_IsAbsentInProduction(string path)
    {
        using var response = await _fixture.Client.SendAsync(Request(path, Credential.Jwt));

        response.StatusCode.ShouldBe(HttpStatusCode.NotFound, $"GET {path} must not be served when Swagger:Enabled is false");
    }

    private HttpRequestMessage Request(string path, Credential credential) => credential switch
    {
        Credential.Jwt => OpenApiHttp.Get(path, jwt: _fixture.Credentials.Jwt),
        Credential.ApiKey => OpenApiHttp.Get(path, apiKey: _fixture.Credentials.ApiKey),
        Credential.UnknownApiKey => OpenApiHttp.Get(path, apiKey: _fixture.Credentials.UnknownApiKey),
        _ => OpenApiHttp.Get(path)
    };
}
