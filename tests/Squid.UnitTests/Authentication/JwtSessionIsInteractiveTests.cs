using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Squid.Api.Extensions;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Account.ApiKeys;
using Squid.Core.Services.Authentication;
using Squid.Core.Settings.PublishedSecrets;
using Squid.Message.Constants;

namespace Squid.UnitTests.Authentication;

/// <summary>
/// The seam that matters: a token the real <see cref="UserTokenService"/> issues, validated by the API's real JWT bearer setup, must be read as an
/// interactive session by the real <see cref="HttpCallerOriginAccessor"/>. Each half is tested alone elsewhere; this proves they agree on the identity type.
/// </summary>
public sealed class JwtSessionIsInteractiveTests
{
    [Fact]
    public async Task SignedInThroughTheRealBearerPipeline_IsAnInteractiveSession()
    {
        var response = await ProbeAsync();

        response.ShouldBe($"{AuthenticationSchemeConstants.JwtSessionAuthenticationType}|True");
    }

    private static async Task<string> ProbeAsync()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { [KnownPublishedSecrets.JwtSymmetricKeyPath] = Guid.NewGuid().ToString("N") }).Build();
        var contentRoot = Path.Combine(Path.GetTempPath(), $"squid-jwt-session-{Guid.NewGuid():N}");
        var port = FreePort();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = Directory.CreateDirectory(contentRoot).FullName });

        builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
        builder.Services.AddCustomAuthentication(configuration);
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddSingleton(Mock.Of<IApiKeyAuthenticationService>());
        builder.Services.AddSingleton(Mock.Of<IUserSessionValidator>(s => s.IsActiveAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()) == Task.FromResult(true)));
        builder.Services.AddSingleton<ICallerOriginAccessor, HttpCallerOriginAccessor>();

        await using var app = builder.Build();

        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapGet("/api/probe", (HttpContext context, ICallerOriginAccessor origin) => $"{context.User.Identity.AuthenticationType}|{origin.IsInteractiveSession}");

        await app.StartAsync();

        var token = new UserTokenService(configuration).GenerateToken(new UserAccount { Id = 1, UserName = "admin", DisplayName = "Admin", IsSystem = false }).AccessToken;

        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var result = await client.GetAsync("/api/probe");

        Directory.Delete(contentRoot, true);

        result.StatusCode.ShouldBe(HttpStatusCode.OK);

        return await result.Content.ReadAsStringAsync();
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
