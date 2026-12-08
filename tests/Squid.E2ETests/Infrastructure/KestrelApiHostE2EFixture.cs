using System.Net.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Squid.E2ETests.Infrastructure;

/// <summary>
/// <see cref="ApiHostE2EFixture{TTestClass}"/> on real Kestrel bound to a free loopback port (port 0) instead of a TestServer, for tests whose
/// subject is the HTTP transport itself (streamed responses, real clients). Everything else is the production host over this fixture's isolated
/// Postgres database. <see cref="AllowedOrigin"/> is the one origin the API's CORS policy allows.
/// </summary>
public class KestrelApiHostE2EFixture<TTestClass> : ApiHostE2EFixture<TTestClass>
{
    public const string AllowedOrigin = "https://allowed.squid-e2e.test";

    public Uri BaseAddress { get; private set; }

    protected override void ConfigureAppConfiguration(IConfigurationBuilder configuration)
    {
        base.ConfigureAppConfiguration(configuration);

        configuration.AddInMemoryCollection(new Dictionary<string, string> { ["AllowableCorsOrigins"] = AllowedOrigin });
    }

    protected override void ConfigureWebHost(IWebHostBuilder web) => web.UseUrls("http://127.0.0.1:0").ConfigureTestServices(ConfigureTestServices);

    protected override HttpClient CreateClient(IHost host)
    {
        BaseAddress = new Uri(host.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());

        return new HttpClient { BaseAddress = BaseAddress };
    }
}
