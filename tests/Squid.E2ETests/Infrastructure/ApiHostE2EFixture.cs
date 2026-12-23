using System.Net.Http;
using Autofac;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Squid.Api;
using Squid.Core.Services.Account;
using Squid.Core.Services.Jobs;
using Squid.Core.Settings.SelfCert;
using Squid.E2ETests.Authentication;
using Squid.Message.Commands.Account;
using Squid.Message.Enums.Account;
using Squid.Message.Models.Account;

namespace Squid.E2ETests.Infrastructure;

/// <summary>
/// Hosts the production API host (<c>Program.CreateHostBuilder</c> → Autofac + <c>SquidModule</c> + <see cref="Startup"/>) in-process on a
/// <see cref="TestServer"/>, over this fixture's isolated Postgres database and the configured Redis. Only the network server is swapped:
/// Kestrel (and its SelfCert TLS) is replaced by the TestServer, so no port is bound. The Hangfire job server is removed because it would
/// execute jobs from the shared Redis storage against this database, and recurring-job registration goes to a no-op client for the same reason.
/// The content root carries a minimal <c>wwwroot</c> so the bundled-SPA branch of the pipeline is live.
/// </summary>
public class ApiHostE2EFixture<TTestClass> : AuthenticationE2EFixture<TTestClass>
{
    public const string SpaIndexMarker = "squid-api-host-e2e-spa";
    public const string SpaAssetPath = "assets/app.js";

    private const string Password = "123456";

    private IConfiguration _configuration;
    private string _contentRoot;
    private IHost _host;

    public HttpClient Client { get; private set; }

    public ApiCredentials Credentials { get; private set; }

    public IServiceProvider Services => _host.Services;

    /// <summary>Seeds a credential through the account service while HTTP key creation is disabled.</summary>
    public async Task<CreateApiKeyResponseData> CreateApiKeyAsync(string jwt, string description, ApiKeyKind kind = ApiKeyKind.User, int? expiresInDays = null)
    {
        var current = await new ApiCall(HttpMethod.Get, "/auth/me") { Jwt = jwt }.SendAsync<UserAccountDto>(Client).ConfigureAwait(false);

        return await Run<IAccountService, CreateApiKeyResponseData>(service => service.CreateApiKeyAsync(
            current.Data!.Id,
            new CreateApiKeyCommand { Description = description, ExpiresInDays = expiresInDays },
            kind)).ConfigureAwait(false);
    }

    /// <summary>The host environment the API runs in; production unless a fixture needs the Development-only pipeline.</summary>
    protected virtual string EnvironmentName => Environments.Production;

    protected override void RegisterOverrides(ContainerBuilder builder, IConfiguration configuration)
    {
        base.RegisterOverrides(builder, configuration);

        _configuration = configuration;
    }

    protected override async Task OnInitializedAsync()
    {
        _contentRoot = CreateContentRootWithBundledSpa();

        _host = BuildHost();
        await _host.StartAsync().ConfigureAwait(false);

        Client = CreateClient(_host);
        Credentials = await CreateCredentialsAsync().ConfigureAwait(false);
    }

    protected override async Task OnDisposingAsync()
    {
        Client?.Dispose();

        if (_host != null)
        {
            await _host.StopAsync().ConfigureAwait(false);
            _host.Dispose();
        }

        if (_contentRoot != null && Directory.Exists(_contentRoot)) Directory.Delete(_contentRoot, true);
    }

    /// <summary>Stops the host the way a deploy does (ApplicationStopping, open responses, background services); the fixture's own disposal stops it again, which is harmless.</summary>
    public Task StopHostAsync() => _host.StopAsync();

    public IReadOnlyList<RouteEndpoint> ControllerEndpoints() => Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().Where(IsControllerAction).ToList();

    public async Task<AuthorizationPolicy> ResolveEffectivePolicyAsync(Endpoint endpoint)
    {
        var provider = Services.GetRequiredService<IAuthorizationPolicyProvider>();

        var combined = await AuthorizationPolicy.CombineAsync(provider, endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>(), endpoint.Metadata.GetOrderedMetadata<AuthorizationPolicy>()).ConfigureAwait(false);

        return combined ?? await provider.GetFallbackPolicyAsync().ConfigureAwait(false);
    }

    private static bool IsControllerAction(Endpoint endpoint) => endpoint.Metadata.GetMetadata<ControllerActionDescriptor>() != null;

    private IHost BuildHost() =>
        Program.CreateHostBuilder(Array.Empty<string>(), _configuration)
            .UseContentRoot(_contentRoot)
            .UseEnvironment(EnvironmentName)
            .ConfigureAppConfiguration(ConfigureAppConfiguration)
            .ConfigureContainer<ContainerBuilder>(RegisterTestOverrides)
            .ConfigureWebHost(ConfigureWebHost)
            .Build();

    /// <summary>The host's configuration: this fixture's; a fixture that needs a setting of its own adds it after calling this.</summary>
    protected virtual void ConfigureAppConfiguration(IConfigurationBuilder configuration) => configuration.AddConfiguration(_configuration);

    /// <summary>The network server: a TestServer (no port), unless a fixture needs a real one.</summary>
    protected virtual void ConfigureWebHost(IWebHostBuilder web) => web.UseTestServer().ConfigureTestServices(ConfigureTestServices);

    /// <summary>The client tests call the host with.</summary>
    protected virtual HttpClient CreateClient(IHost host) => host.GetTestClient();

    private void RegisterTestOverrides(ContainerBuilder builder)
    {
        builder.RegisterInstance(LifetimeScope.Resolve<SelfCertSetting>()).AsSelf().SingleInstance();
        builder.RegisterType<NoOpBackgroundJobClient>().As<ISquidBackgroundJobClient>().InstancePerLifetimeScope();

        RegisterHostOverrides(builder);
    }

    /// <summary>The hosted API's own registrations a fixture replaces.</summary>
    protected virtual void RegisterHostOverrides(ContainerBuilder builder) { }

    /// <summary>The host's services after the production registrations; a fixture that needs more (a test-only convention) adds it after calling this.</summary>
    protected virtual void ConfigureTestServices(IServiceCollection services) => RemoveHangfireJobServer(services);

    private static void RemoveHangfireJobServer(IServiceCollection services)
    {
        var jobServers = services.Where(IsHangfireHostedService).ToList();

        if (jobServers.Count == 0)
            throw new InvalidOperationException("No Hangfire hosted service found to remove; the API host would otherwise run a job server against shared Redis storage");

        foreach (var descriptor in jobServers) services.Remove(descriptor);
    }

    private static bool IsHangfireHostedService(ServiceDescriptor descriptor)
    {
        if (descriptor.ServiceType != typeof(IHostedService)) return false;

        var implementation = descriptor.ImplementationType ?? descriptor.ImplementationInstance?.GetType() ?? descriptor.ImplementationFactory?.Method.ReturnType;

        return implementation?.Namespace?.StartsWith("Hangfire", StringComparison.Ordinal) == true;
    }

    private static string CreateContentRootWithBundledSpa()
    {
        var contentRoot = Path.Combine(Path.GetTempPath(), $"squid-api-host-e2e-{Guid.NewGuid():N}");
        var webRoot = Path.Combine(contentRoot, "wwwroot");

        Directory.CreateDirectory(Path.Combine(webRoot, "assets"));
        File.WriteAllText(Path.Combine(webRoot, "index.html"), $"<!doctype html><title>{SpaIndexMarker}</title>");
        File.WriteAllText(Path.Combine(webRoot, SpaAssetPath), $"console.log('{SpaIndexMarker}');");

        return contentRoot;
    }

    private async Task<ApiCredentials> CreateCredentialsAsync()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var user = await CreateUserAsync($"api-host-e2e-{suffix}", Password).ConfigureAwait(false);
        var login = await LoginAsync(user.UserAccount.UserName, Password).ConfigureAwait(false);

        var credentials = new ApiCredentials(login.AccessToken, $"api-host-e2e-key-{suffix}", $"api-host-e2e-disabled-{suffix}", $"api-host-e2e-unknown-{suffix}");

        await AddApiKeyAsync(user.UserAccount.Id, credentials.ApiKey).ConfigureAwait(false);
        await AddApiKeyAsync(user.UserAccount.Id, credentials.DisabledApiKey, isDisabled: true).ConfigureAwait(false);

        return credentials;
    }
}

public sealed record ApiCredentials(string Jwt, string ApiKey, string DisabledApiKey, string UnknownApiKey);
