using System.Net.Http;
using System.Net.Http.Headers;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.OpenApi.Models;
using Microsoft.OpenApi.Readers;
using Shouldly;
using Squid.Api.Authentication.ApiKey;
using Squid.E2ETests.Infrastructure;

namespace Squid.E2ETests.OpenApi;

/// <summary>Requests to the hosted API's OpenAPI routes, and the OpenAPI 3 reader the tests parse the answers with.</summary>
public static class OpenApiHttp
{
    public static string DocumentPath(string documentName) => $"/api/openapi/{documentName}.json";

    public static HttpRequestMessage Get(string path, string jwt = null, string apiKey = null, string ifNoneMatch = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, path);

        if (jwt != null) request.Headers.Authorization = new AuthenticationHeaderValue(JwtBearerDefaults.AuthenticationScheme, jwt);
        if (apiKey != null) request.Headers.Add(ApiKeyAuthenticationHandler.HeaderName, apiKey);
        if (ifNoneMatch != null) request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);

        return request;
    }

    public static async Task<string> ReadDocumentJsonAsync<TTestClass>(ApiHostE2EFixture<TTestClass> fixture, string documentName)
    {
        using var response = await fixture.Client.SendAsync(Get(DocumentPath(documentName), jwt: fixture.Credentials.Jwt)).ConfigureAwait(false);

        response.IsSuccessStatusCode.ShouldBeTrue($"GET {DocumentPath(documentName)} answered {(int)response.StatusCode}");

        return await response.Content.ReadAsStringAsync().ConfigureAwait(false);
    }

    public static (OpenApiDocument Document, OpenApiDiagnostic Diagnostic) Parse(string json)
    {
        var document = new OpenApiStringReader().Read(json, out var diagnostic);

        return (document, diagnostic);
    }
}
