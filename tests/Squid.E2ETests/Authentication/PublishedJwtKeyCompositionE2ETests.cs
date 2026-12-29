using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using Moq;
using Shouldly;
using Xunit;
using Squid.Api.Extensions;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Account.ApiKeys;
using Squid.Core.Services.Authentication;
using Squid.Core.Setup.Secrets;
using Squid.Core.Settings.PublishedSecrets;
using Squid.IntegrationTests.Base;

namespace Squid.E2ETests.Authentication;

/// <summary>
/// The start-up composition end to end, over a real migrated Postgres database: the shipped configuration (the published JWT key) goes
/// through <see cref="PublishedSecretReplacer"/> exactly as Program does it, the result is layered over the configuration, and the API's real
/// bearer authentication is built from that. Fidelity: high for the replacer, store, token service and authentication setup; the host
/// itself is not started here (Program wires the same calls, pinned by a unit test).
/// </summary>
[Trait("Category", "PublishedJwtKeyE2E")]
public class PublishedJwtKeyCompositionE2ETests : TestBase
{
    private const string SettingPath = KnownPublishedSecrets.JwtSymmetricKeyPath;
    private const string Published = KnownPublishedSecrets.PublishedJwtSymmetricKey;

    public PublishedJwtKeyCompositionE2ETests() : base("PublishedJwtComposition", "squid_e2e_published_jwt")
    {
    }

    [Fact]
    public async Task WithoutTheReplacement_AForgedAdministratorTokenIsAccepted()
    {
        (await StatusAsync(Shipped(), Forge(Published))).ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task WithTheReplacement_TheForgedTokenIsRefused_AndRealSignInsStillWork()
    {
        var configuration = await StartupConfigurationAsync();

        (await StatusAsync(configuration, Forge(Published))).ShouldBe(HttpStatusCode.Unauthorized);
        (await StatusAsync(configuration, new UserTokenService(configuration).GenerateToken(User()).AccessToken)).ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task AfterARestart_ATokenIssuedBeforeItIsStillValid()
    {
        var issued = new UserTokenService(await StartupConfigurationAsync()).GenerateToken(User()).AccessToken;

        (await StatusAsync(await StartupConfigurationAsync(), issued)).ShouldBe(HttpStatusCode.OK);
    }

    private async Task<IConfiguration> StartupConfigurationAsync()
    {
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));
        var secrets = PublishedSecretReplacer.Resolve(Shipped(), connectionString, isDevelopment: false);

        return new ConfigurationBuilder().AddConfiguration(Shipped()).AddInMemoryCollection(secrets).Build();
    }

    private static IConfiguration Shipped() => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { [SettingPath] = Published }).Build();

    private static UserAccount User() => new() { Id = 1, UserName = "admin", DisplayName = "Admin" };

    private static string Forge(string key)
    {
        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key.PadRight(32, '\0'))), SecurityAlgorithms.HmacSha256);
        var token = new JwtSecurityToken("squid", "squid-api", [new Claim(ClaimTypes.NameIdentifier, "1"), new Claim(ClaimTypes.Name, "admin")], expires: DateTime.UtcNow.AddHours(1), signingCredentials: credentials);

        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static async Task<HttpStatusCode> StatusAsync(IConfiguration configuration, string token)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);

        listener.Start();

        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        listener.Stop();

        var builder = WebApplication.CreateBuilder();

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

        return (await client.GetAsync("/api/protected")).StatusCode;
    }
}
