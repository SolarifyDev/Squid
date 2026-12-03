using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Squid.Api.Setup;
using Squid.Core.Persistence;
using Squid.Core.Settings.PublishedSecrets;
using Squid.IntegrationTests.Base;
using Xunit;

namespace Squid.E2ETests.Authentication;

/// <summary>
/// The replacement decision against a real generic host built the way Program builds it (<c>Host.CreateDefaultBuilder(args)</c> plus the
/// replacement registered last): a real key supplied by ANY of the host's sources is left alone with no database access, and the published
/// value arriving from any of them is replaced. Fidelity: high for the host's configuration precedence and the replacer; the web layer is
/// not started. Serialised with every other test that touches process environment variables.
/// </summary>
[Collection("ProcessEnvironment")]
[Trait("Category", "PublishedJwtKeyE2E")]
public class PublishedSecretHostE2ETests : TestBase
{
    private const string SettingPath = KnownPublishedSecrets.JwtSymmetricKeyPath;
    private const string EnvironmentVariable = "Authentication__Jwt__SymmetricKey";
    private const string Published = KnownPublishedSecrets.PublishedJwtSymmetricKey;
    private const string RealKey = "the-operators-real-key-from-another-source-0123456789";
    private const string Unreachable = "Host=127.0.0.1;Port=1;Database=none;Timeout=1;Pooling=false";

    public PublishedSecretHostE2ETests() : base("PublishedSecretHost", "squid_e2e_published_secret_host")
    {
    }

    [Theory]
    [InlineData("environment-file")]
    [InlineData("command-line")]
    [InlineData("environment-variable")]
    public void RealKey_FromAnySourceButTheShippedFile_IsLeftUntouched_WithoutTouchingTheDatabase(string source)
    {
        using var host = new HostUnderTest(Unreachable, source, RealKey);

        host.HostConfiguration[SettingPath].ShouldBe(RealKey);
        host.ModuleConfiguration[SettingPath].ShouldBe(Published, "the DI module's own configuration is not rewritten when nothing was replaced");
    }

    [Theory]
    [InlineData("environment-file")]
    [InlineData("command-line")]
    [InlineData("environment-variable")]
    public async Task PublishedKey_FromAnySource_IsReplaced_InTheHostAndInTheModuleConfiguration(string source)
    {
        using var host = new HostUnderTest(await ConnectionAsync(), source, Published);

        var stored = await Run<SquidDbContext, string>(db => db.Database.SqlQueryRaw<string>($"SELECT value AS \"Value\" FROM server_secret WHERE name = '{SettingPath}'").SingleAsync());

        host.HostConfiguration[SettingPath].ShouldBe(stored);
        host.ModuleConfiguration[SettingPath].ShouldBe(stored);
        stored.ShouldNotBe(Published);
    }

    [Fact]
    public void ShippedFileAlone_WithTheDevelopmentEnvironment_KeepsThePublishedKey()
    {
        using var host = new HostUnderTest(Unreachable, "none", null, "Development");

        host.HostConfiguration[SettingPath].ShouldBe(Published);
    }

    private Task<string> ConnectionAsync() => Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));

    private sealed class HostUnderTest : IDisposable
    {
        private readonly string _contentRoot = Path.Combine(Path.GetTempPath(), $"squid-secret-host-{Guid.NewGuid():N}");
        private readonly string _previousEnvironmentVariable = Environment.GetEnvironmentVariable(EnvironmentVariable);
        private readonly IHost _host;

        public HostUnderTest(string connectionString, string source, string key, string environment = "Production")
        {
            Directory.CreateDirectory(_contentRoot);

            // The shipped file: the published key and the database to use. Everything else arrives from the source under test.
            WriteJson("appsettings.json", Published, connectionString);

            var args = new List<string>();

            if (source == "environment-file") WriteJson($"appsettings.{environment}.json", key, null);
            if (source == "command-line") args.Add($"--{SettingPath}={key}");
            if (source == "environment-variable") Environment.SetEnvironmentVariable(EnvironmentVariable, key);

            ModuleConfiguration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { [SettingPath] = Published }).Build();

            _host = Host.CreateDefaultBuilder(args.ToArray()).UseContentRoot(_contentRoot).UseEnvironment(environment).ReplacePublishedSecrets(ModuleConfiguration).Build();
        }

        public IConfiguration ModuleConfiguration { get; }

        public IConfiguration HostConfiguration => _host.Services.GetRequiredService<IConfiguration>();

        public void Dispose()
        {
            _host.Dispose();
            Environment.SetEnvironmentVariable(EnvironmentVariable, _previousEnvironmentVariable);
            Directory.Delete(_contentRoot, true);
        }

        private void WriteJson(string name, string key, string connectionString)
        {
            var document = new Dictionary<string, object> { ["Authentication"] = new { Jwt = new { SymmetricKey = key } } };

            if (connectionString != null) document["SquidStore"] = new { ConnectionString = connectionString };

            File.WriteAllText(Path.Combine(_contentRoot, name), JsonSerializer.Serialize(document));
        }
    }
}
