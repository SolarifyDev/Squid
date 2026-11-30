using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Squid.Api.Extensions;
using Squid.Message.Response;

namespace Squid.UnitTests.Setup;

public sealed class ApiErrorContractTests : IAsyncLifetime
{
    private WebApplication _app;
    private HttpClient _client;

    public async Task InitializeAsync()
    {
        var port = FreePort();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Services
            .AddControllers()
            .AddApplicationPart(typeof(ApiErrorContractTests).Assembly);
        builder.Services.AddSquidApiBehavior();

        _app = builder.Build();
        _app.MapControllers();

        await _app.StartAsync();

        _client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    [Fact]
    public async Task InvalidModel_ReturnsSquidResponseEnvelope()
    {
        using var content = new StringContent("{}", Encoding.UTF8, "application/json");

        var response = await _client.PostAsync("/api/api-error-contract", content);

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var body = await response.Content.ReadFromJsonAsync<SquidResponse>();
        body.ShouldNotBeNull();
        body.Code.ShouldBe(HttpStatusCode.BadRequest);
        body.Msg.ShouldNotBeNullOrWhiteSpace();
        body.FieldErrors.ShouldNotBeNull();
        var nameError = body.FieldErrors.ShouldHaveSingleItem();
        nameError.Field.ShouldBe(nameof(ApiErrorContractRequest.Name));
        nameError.Message.ShouldNotBeNullOrWhiteSpace();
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

[ApiController]
[Route("api/api-error-contract")]
public sealed class ApiErrorContractTestController : ControllerBase
{
    [HttpPost]
    public IActionResult Post([FromBody] ApiErrorContractRequest request) => Ok(request);
}

public sealed class ApiErrorContractRequest
{
    [Required]
    public string Name { get; set; }
}
