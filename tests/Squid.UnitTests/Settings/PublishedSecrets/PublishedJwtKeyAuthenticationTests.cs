using System.IdentityModel.Tokens.Jwt;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Squid.Api.Extensions;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Account.ApiKeys;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.Idempotency;
using Squid.Core.Settings.Authentication;
using Squid.Core.Settings.PublishedSecrets;

namespace Squid.UnitTests.Settings.PublishedSecrets;

/// <summary>
/// The API's real JWT bearer setup, with the configuration Program hands it: the shipped one (the published key), the shipped one with the
/// per-install replacement layered over it (what <c>PublishedSecretReplacer</c> returns), and one with a key of the install's own.
/// </summary>
public sealed class PublishedJwtKeyAuthenticationTests
{
    private const string Path_ = KnownPublishedSecrets.JwtSymmetricKeyPath;
    private const string Published = KnownPublishedSecrets.PublishedJwtSymmetricKey;
    private const string Replacement = "per-install-replacement-key-0123456789-abcdefghijklmnopqrstuvwxyz";
    private const string OwnKey = "the-operators-own-signing-key-0123456789";

    [Fact]
    public async Task ShippedConfiguration_AcceptsATokenForgedWithThePublishedKey()
    {
        // The hazard: nothing but the replacement step stands between the committed key and a forged administrator sign-in.
        (await StatusOfAsync(Configuration(Published), Forge(Published))).ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ReplacedConfiguration_RejectsATokenForgedWithThePublishedKey()
    {
        (await StatusOfAsync(Replaced(), Forge(Published))).ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ReplacedConfiguration_RejectsATokenAnInstallIssuedBeforeTheReplacement()
    {
        var issuedBefore = new UserTokenService(Configuration(Published)).GenerateToken(User()).AccessToken;

        (await StatusOfAsync(Replaced(), issuedBefore)).ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ReplacedConfiguration_AcceptsATokenItsOwnTokenServiceIssues()
    {
        var token = new UserTokenService(Replaced()).GenerateToken(User()).AccessToken;

        (await StatusOfAsync(Replaced(), token)).ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ConfiguredOwnKey_IsValidatedExactlyAsBefore_AndTheShippedKeyIsStillRefused()
    {
        var configuration = Configuration(OwnKey);

        (await StatusOfAsync(configuration, Forge(OwnKey))).ShouldBe(HttpStatusCode.OK);
        (await StatusOfAsync(configuration, new UserTokenService(configuration).GenerateToken(User()).AccessToken)).ShouldBe(HttpStatusCode.OK);
        (await StatusOfAsync(configuration, Forge(Published))).ShouldBe(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task ConfiguredShortKey_StillWorks_ItIsPaddedNotReplaced()
    {
        (await StatusOfAsync(Configuration("short"), Forge("short"))).ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public void ConfiguredOwnKey_NeedsNoReplacement_SoTheSettingIsNeverLayered()
    {
        KnownPublishedSecrets.All.Single().NeedsReplacement(OwnKey).ShouldBeFalse();
        new JwtSymmetricKeySetting(Configuration(OwnKey)).Value.ShouldBe(OwnKey);
    }

    [Fact]
    public void IdempotencyHashKey_FollowsTheEffectiveKey_NotThePublishedOne()
    {
        var published = new IdempotencyRequestHash(new JwtSymmetricKeySetting(Configuration(Published))).Of(new { A = 1 });
        var replaced = new IdempotencyRequestHash(new JwtSymmetricKeySetting(Replaced())).Of(new { A = 1 });

        replaced.ShouldNotBe(published);
    }

    private static IConfiguration Configuration(string key) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { [Path_] = key }).Build();

    // The same layering Program applies: the shipped configuration, then the replacement on top.
    private static IConfiguration Replaced() => new ConfigurationBuilder().AddConfiguration(Configuration(Published)).AddInMemoryCollection(new Dictionary<string, string> { [Path_] = Replacement }).Build();

    private static UserAccount User() => new() { Id = 1, UserName = "admin", DisplayName = "Admin", IsSystem = false };

    private static string Forge(string key)
    {
        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key.PadRight(32, '\0'))), SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken("squid", "squid-api", [new Claim(ClaimTypes.NameIdentifier, "1"), new Claim(ClaimTypes.Name, "admin")], expires: DateTime.UtcNow.AddHours(1), signingCredentials: credentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static async Task<HttpStatusCode> StatusOfAsync(IConfiguration configuration, string token)
    {
        var contentRoot = Path.Combine(Path.GetTempPath(), $"squid-jwt-{Guid.NewGuid():N}");
        var port = FreePort();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = Directory.CreateDirectory(contentRoot).FullName });

        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Services.AddCustomAuthentication(configuration);
        builder.Services.AddSingleton(Mock.Of<IApiKeyAuthenticationService>());
        builder.Services.AddSingleton(Mock.Of<IUserSessionValidator>(s => s.IsActiveAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()) == Task.FromResult(true)));

        await using var app = builder.Build();

        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/api/protected", () => "ok");

        await app.StartAsync();

        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var status = (await client.GetAsync("/api/protected")).StatusCode;

        Directory.Delete(contentRoot, true);

        return status;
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
