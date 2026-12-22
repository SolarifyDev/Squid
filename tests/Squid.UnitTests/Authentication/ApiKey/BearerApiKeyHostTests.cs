using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Squid.Api.Extensions;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Account.ApiKeys;
using Squid.Core.Services.Authentication;
using Squid.Core.Settings.PublishedSecrets;
using Squid.Message.Enums.Account;
using Squid.Message.Models.Account;
using Xunit;

namespace Squid.UnitTests.Authentication.ApiKey;

/// <summary>
/// The API's real authentication setup (<c>AddCustomAuthentication</c>: JwtBearer and the ApiKey scheme behind the default policy) on Kestrel, with
/// the key lookup stubbed. Pins the seam between the two schemes: a key sent as a bearer token is the ApiKey scheme's alone, so JwtBearer neither
/// fails on it, logs that failure, nor adds <c>error="invalid_token"</c> to its challenge; a real JWT and a malformed one are handled as before.
/// </summary>
public sealed class BearerApiKeyHostTests : IAsyncLifetime
{
    private const string JwtBearerCategory = "Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerHandler";
    private const int ActiveUserId = 1;

    private readonly string _contentRoot = Path.Combine(Path.GetTempPath(), $"squid-bearer-key-{Guid.NewGuid():N}");
    private readonly string _validKey = ApiKeyMaterial.Generate();
    private readonly string _rejectedKey = ApiKeyMaterial.Generate();
    private readonly CapturingLoggerProvider _logs = new();
    private IConfiguration _configuration;
    private WebApplication _app;
    private HttpClient _client;

    public async Task InitializeAsync()
    {
        var port = FreePort();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = Directory.CreateDirectory(_contentRoot).FullName });

        _configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { [KnownPublishedSecrets.JwtSymmetricKeyPath] = "unit-test-key-that-is-long-enough-1234567890" }).Build();

        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Logging.ClearProviders().SetMinimumLevel(LogLevel.Trace).AddProvider(_logs);
        builder.Services.AddCustomAuthentication(_configuration);
        builder.Services.AddSingleton(ApiKeys());
        builder.Services.AddSingleton(Mock.Of<IUserSessionValidator>(s => s.IsActiveAsync(ActiveUserId, It.IsAny<int>(), It.IsAny<CancellationToken>()) == Task.FromResult(true)));

        _app = builder.Build();
        _app.UseRouting();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapGet("/api/protected", (ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name));

        await _app.StartAsync();

        _client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        Directory.Delete(_contentRoot, true);
    }

    [Fact]
    public async Task ValidKeyAsBearer_Authenticates_AndJwtBearerStaysSilent()
    {
        using var response = await SendAsync($"Bearer {_validKey}");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).ShouldBe("key-owner");
        JwtBearerFailures().ShouldBeEmpty("JwtBearer must leave an API key alone instead of failing (and logging) on it");
    }

    [Fact]
    public async Task RejectedKeyAsBearer_Gets401_WithThePlainBearerChallengeAndTheKeyReason()
    {
        using var response = await SendAsync($"Bearer {_rejectedKey}");

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        Challenges(response).ShouldBe(["Bearer", "ApiKey error=\"invalid_token\", error_description=\"The API key is not valid\""], "the same challenge an X-API-KEY that is rejected gets");
        JwtBearerFailures().ShouldBeEmpty();
    }

    [Fact]
    public async Task RealJwt_StillAuthenticatesThroughJwtBearer()
    {
        using var response = await SendAsync($"Bearer {JwtOf(ActiveUserId)}");

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).ShouldBe("jwt-user");
    }

    [Fact]
    public async Task RealJwt_OfAnAccountThatIsNoLongerActive_Gets401_WithTheBearerChallenge()
    {
        using var response = await SendAsync($"Bearer {JwtOf(ActiveUserId + 1)}");

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        Challenges(response).ShouldContain("Bearer error=\"invalid_token\"");
    }

    [Fact]
    public async Task MalformedJwt_IsStillValidatedAndRejectedByJwtBearer()
    {
        // Also proves the log capture sees JwtBearer, so the empty-failure assertions above are not vacuous.
        using var response = await SendAsync("Bearer not-a-jwt");

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        Challenges(response).ShouldContain(c => c.StartsWith("Bearer error=\"invalid_token\"", StringComparison.Ordinal));
        JwtBearerFailures().ShouldNotBeEmpty();
    }

    private string JwtOf(int userId) => new UserTokenService(_configuration).GenerateToken(new UserAccount { Id = userId, UserName = "jwt-user", DisplayName = "Jwt User" }).AccessToken;

    private async Task<HttpResponseMessage> SendAsync(string authorization)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/protected");

        request.Headers.TryAddWithoutValidation("Authorization", authorization);

        return await _client.SendAsync(request);
    }

    private IApiKeyAuthenticationService ApiKeys()
    {
        var apiKeys = new Mock<IApiKeyAuthenticationService>();
        var owner = new ApiKeyIdentityDto { KeyId = 5, KeyHint = _validKey[..8], Kind = ApiKeyKind.User, User = new UserAccountDto { Id = 9, UserName = "key-owner" } };

        apiKeys.Setup(s => s.AuthenticateKeyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ApiKeyAuthenticationResultDto { Outcome = ApiKeyAuthenticationOutcome.Rejected });
        apiKeys.Setup(s => s.AuthenticateKeyAsync(_validKey, It.IsAny<CancellationToken>())).ReturnsAsync(new ApiKeyAuthenticationResultDto { Outcome = ApiKeyAuthenticationOutcome.Authenticated, Identity = owner });

        return apiKeys.Object;
    }

    /// <summary>JwtBearer's "Failed to validate the token" and "Bearer was not authenticated. Failure message: …" (both Information); "was challenged" is not a failure.</summary>
    private List<string> JwtBearerFailures() => _logs.Entries.Where(e => e.Category == JwtBearerCategory && e.Level >= LogLevel.Information && IsFailure(e.Message)).Select(e => e.Message).ToList();

    private static bool IsFailure(string message) => message.Contains("Failed to validate", StringComparison.Ordinal) || message.Contains("Failure message", StringComparison.Ordinal);

    private static string[] Challenges(HttpResponseMessage response) => response.Headers.WwwAuthenticate.Select(h => h.ToString()).ToArray();

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);

        listener.Start();

        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        listener.Stop();

        return port;
    }

    private sealed record LogEntry(string Category, LogLevel Level, string Message);

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<LogEntry> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, Entries);

        public void Dispose()
        {
        }
    }

    private sealed class CapturingLogger(string category, ConcurrentQueue<LogEntry> entries) : ILogger
    {
        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter) => entries.Enqueue(new LogEntry(category, logLevel, formatter(state, exception)));
    }
}
