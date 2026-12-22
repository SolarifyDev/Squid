using System.Net.Http;
using System.Net.Http.Headers;
using System.IO;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi.Models;
using Microsoft.OpenApi.Writers;
using Microsoft.OpenApi.Readers;
using Swashbuckle.AspNetCore.Swagger;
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

    public static Task<string> ReadDocumentJsonAsync<TTestClass>(ApiHostE2EFixture<TTestClass> fixture, string documentName)
    {
        var document = fixture.Services.GetRequiredService<ISwaggerProvider>().GetSwagger(documentName);
        using var text = new StringWriter();
        document.SerializeAsV3(new OpenApiJsonWriter(text, new OpenApiJsonWriterSettings { Terse = true }));

        return Task.FromResult(text.ToString());
    }

    public static (OpenApiDocument Document, OpenApiDiagnostic Diagnostic) Parse(string json)
    {
        var document = new OpenApiStringReader().Read(json, out var diagnostic);

        return (document, diagnostic);
    }
}
