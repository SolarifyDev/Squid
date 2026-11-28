using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Squid.Api.Extensions;
using Squid.Core.Services.Account;
using Squid.Core.Services.Caching;
using Squid.Message.Models.Account;
using Squid.Message.Response;

namespace Squid.UnitTests.Authentication.ApiKey;

/// <summary>
/// The API's real authentication setup applies a global fallback policy to controllers
/// without an explicit [Authorize] attribute. Those controllers are still API endpoints,
/// so a valid X-API-KEY must authenticate them just like the explicitly attributed ones.
/// </summary>
public sealed class ApiKeyFallbackAuthorizationTests : IAsyncLifetime
{
    private const string JwtKey = "unit-test-key-that-is-long-enough-1234567890";

    private WebApplication _app;
    private HttpClient _client;

    public async Task InitializeAsync()
    {
        var port = FreePort();
        var builder = WebApplication.CreateBuilder();
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Authentication:Jwt:SymmetricKey"] = JwtKey
            })
            .Build();

        var user = new UserAccountDto
        {
            Id = 7,
            UserName = "api-key-user",
            IsDisabled = false
        };

        var accountService = new Mock<IAccountService>();
        accountService
            .Setup(s => s.GetByApiKeyAsync("valid-api-key", It.IsAny<CancellationToken>()))
            .ReturnsAsync(user);

        var cacheManager = new Mock<ICacheManager>();
        cacheManager
            .Setup(c => c.GetOrAddAsync(
                It.IsAny<string>(),
                It.IsAny<Func<string, Task<UserAccountDto>>>(),
                It.IsAny<ICachingSetting>(),
                It.IsAny<CancellationToken>()))
            .Returns((string cacheKey, Func<string, Task<UserAccountDto>> whenNotFound, ICachingSetting _, CancellationToken _) => whenNotFound(cacheKey));

        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Services.AddCustomAuthentication(configuration);
        builder.Services.AddSingleton(accountService.Object);
        builder.Services.AddSingleton(cacheManager.Object);

        _app = builder.Build();
        _app.UseRouting();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapGet("/api/fallback-protected", () => "ok");

        await _app.StartAsync();

        _client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
    }

    [Fact]
    public async Task EndpointWithoutAuthorizeAttribute_AcceptsApiKey()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/fallback-protected");
        request.Headers.Add("X-API-KEY", "valid-api-key");

        var response = await _client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).ShouldBe("ok");
    }

    [Fact]
    public async Task EndpointWithoutAuthorizeAttribute_AcceptsJwt()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/fallback-protected");
        request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", CreateJwt());

        var response = await _client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).ShouldBe("ok");
    }

    [Fact]
    public async Task EndpointWithoutAuthorizeAttribute_WithoutCredentials_IsRejectedWithChallengeEnvelope()
    {
        var response = await _client.GetAsync("/api/fallback-protected");

        await AssertUnauthorizedChallenge(response);
    }

    [Fact]
    public async Task EndpointWithoutAuthorizeAttribute_WithInvalidApiKey_IsRejectedWithChallengeEnvelope()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/fallback-protected");
        request.Headers.Add("X-API-KEY", "invalid-api-key");

        var response = await _client.SendAsync(request);

        await AssertUnauthorizedChallenge(response);
    }

    private static async Task AssertUnauthorizedChallenge(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        response.Headers.Contains("WWW-Authenticate").ShouldBeTrue();

        var body = await response.Content.ReadFromJsonAsync<SquidResponse>();
        body.ShouldNotBeNull();
        body.Code.ShouldBe(HttpStatusCode.Unauthorized);
        body.Msg.ShouldBe("Unauthorized");
    }

    private static string CreateJwt()
    {
        var credentials = new SigningCredentials(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtKey.PadRight(32, '\0'))),
            SecurityAlgorithms.HmacSha256);

        var token = new JwtSecurityToken(
            claims: [new Claim(ClaimTypes.NameIdentifier, "7")],
            expires: DateTime.UtcNow.AddMinutes(5),
            signingCredentials: credentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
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
