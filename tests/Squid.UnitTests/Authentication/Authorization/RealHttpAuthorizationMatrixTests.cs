using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Squid.Api.Extensions;
using Squid.Api.Filters;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Account.ApiKeys;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Teams;
using Squid.Message.Enums;
using Squid.Message.Enums.Account;
using Squid.Message.Models.Account;
using Squid.Message.Response;

namespace Squid.UnitTests.Authentication.Authorization;

public sealed class RealHttpAuthorizationMatrixTests : IAsyncLifetime
{
    private const string JwtKey = "unit-test-key-that-is-long-enough-1234567890";
    private const string SpaceApiKey = "space-api-key";
    private const string SystemApiKey = "system-api-key";
    private const int SpaceUserId = 7;
    private const int SystemUserId = 8;
    private const int SpaceTeamId = 10;
    private const int SystemTeamId = 20;
    private const int SpaceRoleId = 100;
    private const int SystemRoleId = 200;
    private const int SpaceScopedRoleId = 1_000;
    private const int SystemScopedRoleId = 2_000;
    private const int OwnSpaceId = 1;
    private const int OtherSpaceId = 2;
    private static readonly string[] TaskViewSuggestedRoles =
    [
        "System Administrator",
        "Space Owner",
        "Project Deployer",
        "Project Contributor",
        "Project Viewer",
        "Environment Manager"
    ];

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

        var apiKeyAuthenticationService = CreateApiKeyAuthenticationService();
        var teamDataProvider = CreateTeamDataProvider();
        var scopedUserRoleDataProvider = CreateScopedUserRoleDataProvider();
        var userRoleDataProvider = CreateUserRoleDataProvider();

        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Services
            .AddControllers(options =>
            {
                options.Filters.Add<GlobalExceptionFilter>();
                options.Filters.Add<BearerChallengeResultFilter>();
            })
            .AddApplicationPart(typeof(RealHttpAuthorizationMatrixTests).Assembly);
        builder.Services.AddSquidApiBehavior();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddScoped<ApiUser>();
        builder.Services.AddScoped<ICurrentUser>(provider => provider.GetRequiredService<ApiUser>());
        builder.Services.AddScoped<IAuthorizationService, AuthorizationService>();
        builder.Services.AddCustomAuthentication(configuration);
        builder.Services.AddScoped(_ => apiKeyAuthenticationService.Object);
        builder.Services.AddScoped(_ => teamDataProvider.Object);
        builder.Services.AddScoped(_ => scopedUserRoleDataProvider.Object);
        builder.Services.AddScoped(_ => userRoleDataProvider.Object);

        _app = builder.Build();
        _app.UseRouting();
        _app.UseAuthentication();
        _app.UseAuthorization();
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
    public async Task ApiKey_SpaceRole_AccessingOwnSpace_Allows()
    {
        using var request = CreateRequest(OwnSpaceId, AuthKind.ApiKey, SpaceUserId);

        using var response = await _client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Jwt_SpaceRole_AccessingOwnSpace_Allows()
    {
        using var request = CreateRequest(OwnSpaceId, AuthKind.Jwt, SpaceUserId);

        using var response = await _client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(AuthKind.ApiKey)]
    [InlineData(AuthKind.Jwt)]
    public async Task SpaceRole_AccessingAnotherSpace_ReturnsForbiddenEnvelope(AuthKind authKind)
    {
        using var request = CreateRequest(OtherSpaceId, authKind, SpaceUserId);

        using var response = await _client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var body = await response.Content.ReadFromJsonAsync<SquidResponse>();
        body.ShouldNotBeNull();
        body.Code.ShouldBe(HttpStatusCode.Forbidden);
        body.MissingPermission.ShouldBe(nameof(Permission.TaskView));
        body.SuggestedRoles.OrderBy(role => role).ShouldBe(TaskViewSuggestedRoles.OrderBy(role => role));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(OwnSpaceId)]
    public async Task ApiKey_SystemRoleWithAdministerSystem_AllowsAtSystemAndSpaceLevel(int? spaceId)
    {
        using var request = CreateRequest(spaceId, AuthKind.ApiKey, SystemUserId);

        using var response = await _client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(OwnSpaceId)]
    public async Task Jwt_SystemRoleWithAdministerSystem_AllowsAtSystemAndSpaceLevel(int? spaceId)
    {
        using var request = CreateRequest(spaceId, AuthKind.Jwt, SystemUserId);

        using var response = await _client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task MissingCredentials_ReturnsUnauthorizedChallengeEnvelope()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, MatrixPath(OwnSpaceId));

        using var response = await _client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ShouldHaveSingleItem().Scheme.ShouldBe("Bearer");
        var body = await response.Content.ReadFromJsonAsync<SquidResponse>();
        body.ShouldNotBeNull();
        body.Code.ShouldBe(HttpStatusCode.Unauthorized);
        body.Msg.ShouldBe("Unauthorized");
    }

    [Fact]
    public async Task PresentedApiKey_AlsoChallengedByBearer_ReturnsBothChallengesAndOneEnvelope()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, MatrixPath(OwnSpaceId));
        request.Headers.Add("X-API-KEY", "invalid-api-key");

        using var response = await _client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.Select(header => header.ToString()).ShouldBe(
            new[] { "ApiKey error=\"invalid_token\", error_description=\"The API key is not valid\"", "Bearer" },
            ignoreOrder: true);
        var body = await response.Content.ReadFromJsonAsync<SquidResponse>();
        body.ShouldNotBeNull();
        body.Code.ShouldBe(HttpStatusCode.Unauthorized);
        body.Msg.ShouldBe("Unauthorized");
    }

    [Fact]
    public async Task ValidJwtAndValidApiKey_UsesTheApiKeyIdentity()
    {
        using var request = CreateRequest(OwnSpaceId, AuthKind.Jwt, SpaceUserId);
        request.Headers.Add("X-API-KEY", SpaceApiKey);

        using var response = await _client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<AuthorizationMatrixResponse>();
        body.ShouldNotBeNull();
        body.UserId.ShouldBe(SpaceUserId);
    }

    [Fact]
    public async Task ValidJwtWithRejectedApiKey_AuthenticatesAsTheJwtUser()
    {
        using var request = CreateRequest(OwnSpaceId, AuthKind.Jwt, SpaceUserId);
        request.Headers.Add("X-API-KEY", "invalid-api-key");

        using var response = await _client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<AuthorizationMatrixResponse>();
        body.ShouldNotBeNull();
        body.UserId.ShouldBe(SpaceUserId);
    }

    [Fact]
    public async Task RejectedJwtWithValidApiKey_AuthenticatesAsTheApiKeyUser()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, MatrixPath(OwnSpaceId));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "rejected-jwt");
        request.Headers.Add("X-API-KEY", SpaceApiKey);

        using var response = await _client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<AuthorizationMatrixResponse>();
        body.ShouldNotBeNull();
        body.UserId.ShouldBe(SpaceUserId);
    }

    [Fact]
    public async Task RejectedJwtAndRejectedApiKey_ReturnsBothChallengesAndOneEnvelope()
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, MatrixPath(OwnSpaceId));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "rejected-jwt");
        request.Headers.Add("X-API-KEY", "invalid-api-key");

        using var response = await _client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.Select(header => header.ToString()).ShouldBe(
            new[] { "ApiKey error=\"invalid_token\", error_description=\"The API key is not valid\"", "Bearer" },
            ignoreOrder: true);
        var body = await response.Content.ReadFromJsonAsync<SquidResponse>();
        body.ShouldNotBeNull();
        body.Code.ShouldBe(HttpStatusCode.Unauthorized);
        body.Msg.ShouldBe("Unauthorized");
    }

    [Fact]
    public async Task ControllerUnauthorizedResult_AddsBearerChallenge()
    {
        using var response = await _client.GetAsync("/api/authorization-matrix/unauthorized-result");

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ShouldHaveSingleItem().Scheme.ShouldBe("Bearer");
    }

    [Fact]
    public async Task BodylessControllerUnauthorizedResult_AddsBearerChallenge()
    {
        using var response = await _client.GetAsync("/api/authorization-matrix/unauthorized-bodyless");

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ShouldHaveSingleItem().Scheme.ShouldBe("Bearer");
    }

    [Fact]
    public async Task ResultFilter_DoesNotOverwriteExistingChallenge()
    {
        using var response = await _client.GetAsync("/api/authorization-matrix/unauthorized-api-key-challenge");

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ShouldHaveSingleItem().ToString().ShouldBe("ApiKey error=\"invalid_token\"");
    }

    [Fact]
    public async Task UnauthorizedAccessException_AddsBearerChallenge()
    {
        using var response = await _client.GetAsync("/api/authorization-matrix/unauthorized-exception");

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ShouldHaveSingleItem().Scheme.ShouldBe("Bearer");

        var body = await response.Content.ReadFromJsonAsync<SquidResponse>();
        body.ShouldNotBeNull();
        body.Code.ShouldBe(HttpStatusCode.Unauthorized);
        body.Msg.ShouldBe("No current user");
    }

    private static HttpRequestMessage CreateRequest(int? spaceId, AuthKind authKind, int userId)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, MatrixPath(spaceId));

        if (authKind == AuthKind.ApiKey)
        {
            request.Headers.Add("X-API-KEY", userId == SpaceUserId ? SpaceApiKey : SystemApiKey);
        }
        else
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", CreateJwt(userId));
        }

        return request;
    }

    private static string MatrixPath(int? spaceId)
        => spaceId.HasValue
            ? $"/api/authorization-matrix?spaceId={spaceId.Value}"
            : "/api/authorization-matrix";

    private static Mock<IApiKeyAuthenticationService> CreateApiKeyAuthenticationService()
    {
        var apiKeyAuthenticationService = new Mock<IApiKeyAuthenticationService>();

        apiKeyAuthenticationService
            .Setup(service => service.AuthenticateKeyAsync(SpaceApiKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(AuthenticatedApiKey(new UserAccountDto { Id = SpaceUserId, UserName = "space-user", IsDisabled = false }));
        apiKeyAuthenticationService
            .Setup(service => service.AuthenticateKeyAsync(SystemApiKey, It.IsAny<CancellationToken>()))
            .ReturnsAsync(AuthenticatedApiKey(new UserAccountDto { Id = SystemUserId, UserName = "system-user", IsDisabled = false }));
        apiKeyAuthenticationService
            .Setup(service => service.AuthenticateKeyAsync("invalid-api-key", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ApiKeyAuthenticationResultDto { Outcome = ApiKeyAuthenticationOutcome.Rejected });

        return apiKeyAuthenticationService;
    }

    private static ApiKeyAuthenticationResultDto AuthenticatedApiKey(UserAccountDto user) => new()
    {
        Outcome = ApiKeyAuthenticationOutcome.Authenticated,
        Identity = new ApiKeyIdentityDto { KeyId = user.Id, User = user }
    };

    private static Mock<ITeamDataProvider> CreateTeamDataProvider()
    {
        var teamDataProvider = new Mock<ITeamDataProvider>();
        teamDataProvider
            .Setup(provider => provider.GetTeamIdsByUserIdAsync(SpaceUserId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([SpaceTeamId]);
        teamDataProvider
            .Setup(provider => provider.GetTeamIdsByUserIdAsync(SystemUserId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([SystemTeamId]);

        return teamDataProvider;
    }

    private static Mock<IScopedUserRoleDataProvider> CreateScopedUserRoleDataProvider()
    {
        var provider = new Mock<IScopedUserRoleDataProvider>();
        provider
            .Setup(dataProvider => dataProvider.GetByTeamIdsAsync(
                It.Is<List<int>>(teamIds => teamIds.Count == 1 && teamIds[0] == SpaceTeamId),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ScopedUserRole
                {
                    Id = SpaceScopedRoleId,
                    TeamId = SpaceTeamId,
                    UserRoleId = SpaceRoleId,
                    SpaceId = OwnSpaceId
                }
            ]);
        provider
            .Setup(dataProvider => dataProvider.GetByTeamIdsAsync(
                It.Is<List<int>>(teamIds => teamIds.Count == 1 && teamIds[0] == SystemTeamId),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(
            [
                new ScopedUserRole
                {
                    Id = SystemScopedRoleId,
                    TeamId = SystemTeamId,
                    UserRoleId = SystemRoleId,
                    SpaceId = null
                }
            ]);

        return provider;
    }

    private static Mock<IUserRoleDataProvider> CreateUserRoleDataProvider()
    {
        var provider = new Mock<IUserRoleDataProvider>();
        provider
            .Setup(dataProvider => dataProvider.GetPermissionsAsync(SpaceRoleId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([nameof(Permission.TaskView)]);
        provider
            .Setup(dataProvider => dataProvider.GetPermissionsAsync(SystemRoleId, It.IsAny<CancellationToken>()))
            .ReturnsAsync([nameof(Permission.AdministerSystem)]);

        return provider;
    }

    private static string CreateJwt(int userId)
    {
        var credentials = new SigningCredentials(
            new SymmetricSecurityKey(Encoding.UTF8.GetBytes(JwtKey.PadRight(32, '\0'))),
            SecurityAlgorithms.HmacSha256);

        var token = new JwtSecurityToken(
            claims:
            [
                new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
                new Claim(ClaimTypes.Name, $"jwt-user-{userId}")
            ],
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

    public enum AuthKind
    {
        ApiKey,
        Jwt
    }
}

[ApiController]
[Route("api/authorization-matrix")]
public sealed class RealHttpAuthorizationMatrixTestController(
    ICurrentUser currentUser,
    IAuthorizationService authorizationService) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] int? spaceId, CancellationToken cancellationToken)
    {
        var userId = currentUser.Id!.Value;

        await authorizationService.EnsurePermissionAsync(
            new PermissionCheckRequest
            {
                UserId = userId,
                Permission = Permission.TaskView,
                SpaceId = spaceId
            },
            cancellationToken);

        return Ok(new AuthorizationMatrixResponse { UserId = userId, SpaceId = spaceId });
    }

    [Microsoft.AspNetCore.Authorization.AllowAnonymous]
    [HttpGet("unauthorized-result")]
    public IActionResult UnauthorizedResult()
        => Unauthorized(new SquidResponse { Code = HttpStatusCode.Unauthorized, Msg = "Invalid token" });

    [Microsoft.AspNetCore.Authorization.AllowAnonymous]
    [HttpGet("unauthorized-bodyless")]
    public IActionResult UnauthorizedBodyless()
        => Unauthorized();

    [Microsoft.AspNetCore.Authorization.AllowAnonymous]
    [HttpGet("unauthorized-api-key-challenge")]
    public IActionResult UnauthorizedApiKeyChallenge()
    {
        Response.Headers.WWWAuthenticate = "ApiKey error=\"invalid_token\"";
        return Unauthorized(new SquidResponse { Code = HttpStatusCode.Unauthorized, Msg = "Invalid API key" });
    }

    [Microsoft.AspNetCore.Authorization.AllowAnonymous]
    [HttpGet("unauthorized-exception")]
    public IActionResult UnauthorizedException()
        => throw new UnauthorizedAccessException("No current user");
}

public sealed class AuthorizationMatrixResponse
{
    public int UserId { get; set; }
    public int? SpaceId { get; set; }
}
