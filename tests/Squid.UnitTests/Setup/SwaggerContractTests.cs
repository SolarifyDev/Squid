using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Squid.Api.Controllers;
using Squid.Api.Extensions;
using Squid.Api.Routing;

namespace Squid.UnitTests.Setup;

public sealed class SwaggerContractTests
{
    [Fact]
    public async Task Production_ExposesSwaggerJson_WithBearerAndApiKeySchemes_ButNoUi()
    {
        await using var host = await SwaggerHost.StartAsync("Production");

        using var document = await GetSwaggerDocumentAsync(host.Client);
        var schemes = document.RootElement
            .GetProperty("components")
            .GetProperty("securitySchemes");

        schemes.TryGetProperty("Bearer", out _).ShouldBeTrue();

        var apiKey = schemes.GetProperty("ApiKey");
        apiKey.GetProperty("type").GetString().ShouldBe("apiKey");
        apiKey.GetProperty("name").GetString().ShouldBe("X-API-KEY");
        apiKey.GetProperty("in").GetString().ShouldBe("header");

        var requirements = document.RootElement
            .GetProperty("security")
            .EnumerateArray()
            .Select(requirement => requirement.EnumerateObject().Select(property => property.Name).ToArray())
            .ToList();

        requirements.Count.ShouldBe(2);
        requirements.Count(schemeNames => schemeNames.SequenceEqual(new[] { "Bearer" })).ShouldBe(1);
        requirements.Count(schemeNames => schemeNames.SequenceEqual(new[] { "ApiKey" })).ShouldBe(1);

        (await host.Client.GetAsync("/swagger/index.html")).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Development_KeepsSwaggerJsonAndUi()
    {
        await using var host = await SwaggerHost.StartAsync("Development");

        using var document = await GetSwaggerDocumentAsync(host.Client);
        document.RootElement.GetProperty("openapi").GetString().ShouldNotBeNullOrWhiteSpace();

        var ui = await host.Client.GetAsync("/swagger/index.html");

        ui.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await ui.Content.ReadAsStringAsync()).ShouldContain("Swagger UI");
    }

    [Fact]
    public async Task TaskList_ExposesExactlyOneSpaceQueryParameter()
    {
        await using var host = await SwaggerHost.StartAsync("Production");

        using var document = await GetSwaggerDocumentAsync(host.Client);
        var parameters = document.RootElement.GetProperty("paths").GetProperty("/api/tasks")
            .GetProperty("get").GetProperty("parameters");

        var spaceParameter = parameters.EnumerateArray()
            .Where(parameter => string.Equals(parameter.GetProperty("name").GetString(), "spaceId", StringComparison.OrdinalIgnoreCase))
            .ShouldHaveSingleItem();
        spaceParameter.GetProperty("in").GetString().ShouldBe("query");
    }

    private static async Task<JsonDocument> GetSwaggerDocumentAsync(HttpClient client)
    {
        var response = await client.GetAsync("/swagger/v1/swagger.json");
        response.StatusCode.ShouldBe(HttpStatusCode.OK);

        return JsonDocument.Parse(await response.Content.ReadAsStringAsync());
    }

    private sealed class SwaggerHost : IAsyncDisposable
    {
        private readonly WebApplication _app;

        private SwaggerHost(WebApplication app, HttpClient client)
        {
            _app = app;
            Client = client;
        }

        public HttpClient Client { get; }

        public static async Task<SwaggerHost> StartAsync(string environmentName)
        {
            var port = FreePort();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = environmentName
            });
            builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
            builder.Services.AddControllers(options => options.AddCanonicalRoutes()).AddApplicationPart(typeof(ServerTaskController).Assembly);
            builder.Services.AddEndpointsApiExplorer();
            builder.Services.AddCustomSwagger();

            var app = builder.Build();
            app.UseCustomSwagger(app.Environment);
            app.MapControllers();
            await app.StartAsync();

            return new SwaggerHost(app, new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") });
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.DisposeAsync();
        }

        private static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();

            return port;
        }
    }
}
