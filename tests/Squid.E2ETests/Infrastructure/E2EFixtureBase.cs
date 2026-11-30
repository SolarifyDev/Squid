using System.IO;
using Autofac;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Serilog;
using Squid.Core;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Jobs;
using Squid.Core.Settings.SelfCert;
using Squid.IntegrationTests.Helpers;
using Xunit;

namespace Squid.E2ETests.Infrastructure;

public class E2EFixtureBase<TTestClass> : IAsyncLifetime
{
    public ILifetimeScope LifetimeScope { get; private set; }

    private string _databaseName;
    private string _connectionString;

    public async Task InitializeAsync()
    {
        var basePath = Path.GetDirectoryName(typeof(E2EFixtureBase<>).Assembly.Location)!;

        var configuration = new ConfigurationBuilder()
            .SetBasePath(basePath)
            .AddJsonFile("appsettings.json")
            .Build();

        // Always include the MultiplexCapturingSink so concurrently-running fixtures
        // can each register their own CapturingLogSink without racing on Log.Logger
        // assignment. The multiplex sink fans out every event to all currently
        // registered fixture sinks; per-fixture LogSink.ContainsMessage checks remain
        // correct because each sink sees a copy of every event (over-reading is fine
        // — substring match against the right text still holds).
        var logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .Enrich.WithProperty("ApplicationContext", "Squid.E2E")
            .WriteTo.Console()
            .WriteTo.Sink(MultiplexCapturingSink.Instance)
            .CreateLogger();

        Log.Logger = logger;

        TestDatabaseNames.SweepLeftoversOnce(configuration["SquidStore:ConnectionString"]!);

        _connectionString = CreateIsolatedConnectionString(configuration["SquidStore:ConnectionString"]!);
        new DbUpRunner(_connectionString).Run();

        configuration["SquidStore:ConnectionString"] = _connectionString;

        var containerBuilder = new ContainerBuilder();
        containerBuilder.RegisterInstance(configuration).As<IConfiguration>().SingleInstance();
        containerBuilder.RegisterModule(new SquidModule(logger, configuration));

        containerBuilder.RegisterInstance(ResolveSelfCertSetting(configuration)).AsSelf().SingleInstance();

        containerBuilder.RegisterType<NoOpBackgroundJobClient>()
            .As<ISquidBackgroundJobClient>()
            .InstancePerLifetimeScope();

        // IMemoryCache is wired by AspNetCore's services.AddMemoryCache() in production
        // (via Startup.cs). The E2E container doesn't go through ASP.NET's
        // ConfigureServices pipeline, so we register the type directly here.
        // Without this, any service that depends on MemoryCacheService (via the
        // CacheManager chain → AccountService → AuthenticationFixture etc.)
        // fails to activate with "Cannot resolve parameter IMemoryCache".
        containerBuilder.Register(_ => new Microsoft.Extensions.Caching.Memory.MemoryCache(
                new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()))
            .As<Microsoft.Extensions.Caching.Memory.IMemoryCache>()
            .SingleInstance();

        RegisterOverrides(containerBuilder, configuration);

        LifetimeScope = containerBuilder.Build();

        await OnInitializedAsync().ConfigureAwait(false);
    }

    public async Task DisposeAsync()
    {
        await OnDisposingAsync().ConfigureAwait(false);

        if (LifetimeScope is IDisposable disposable)
            disposable.Dispose();

        await DropDatabaseAsync().ConfigureAwait(false);
    }

    protected virtual void RegisterOverrides(ContainerBuilder builder, IConfiguration configuration) { }

    protected virtual Task OnInitializedAsync() => Task.CompletedTask;

    protected virtual Task OnDisposingAsync() => Task.CompletedTask;

    public async Task Run<T>(Func<T, Task> action)
    {
        await using var scope = LifetimeScope.BeginLifetimeScope();
        await action(scope.Resolve<T>()).ConfigureAwait(false);
    }

    public async Task Run<T1, T2>(Func<T1, T2, Task> action)
    {
        await using var scope = LifetimeScope.BeginLifetimeScope();
        await action(scope.Resolve<T1>(), scope.Resolve<T2>()).ConfigureAwait(false);
    }

    public async Task Run<T1, T2, T3>(Func<T1, T2, T3, Task> action)
    {
        await using var scope = LifetimeScope.BeginLifetimeScope();
        await action(scope.Resolve<T1>(), scope.Resolve<T2>(), scope.Resolve<T3>()).ConfigureAwait(false);
    }

    public async Task<TR> Run<T, TR>(Func<T, Task<TR>> action)
    {
        await using var scope = LifetimeScope.BeginLifetimeScope();
        return await action(scope.Resolve<T>()).ConfigureAwait(false);
    }

    /// <summary>A scope with extra registrations, e.g. one Squid server of several sharing this database (its own temporary root).</summary>
    public async Task<TR> Run<T, TR>(Func<T, Task<TR>> action, Action<ContainerBuilder> extraRegistration)
    {
        await using var scope = LifetimeScope.BeginLifetimeScope(extraRegistration);
        return await action(scope.Resolve<T>()).ConfigureAwait(false);
    }

    private string CreateIsolatedConnectionString(string baseConnectionString)
    {
        _databaseName = TestDatabaseNames.ForProcess($"squid_e2e_{typeof(TTestClass).Name.ToLowerInvariant()}");

        var builder = new NpgsqlConnectionStringBuilder(baseConnectionString)
        {
            Database = _databaseName
        };

        return builder.ToString();
    }

    private async Task DropDatabaseAsync()
    {
        if (string.IsNullOrEmpty(_databaseName)) return;

        if (!_databaseName.StartsWith("squid_e2e_", StringComparison.OrdinalIgnoreCase)) return;

        var builder = new NpgsqlConnectionStringBuilder(_connectionString)
        {
            Database = "postgres"
        };

        await using var conn = new NpgsqlConnection(builder.ToString());
        await conn.OpenAsync().ConfigureAwait(false);

        await using var terminateCmd = conn.CreateCommand();
        terminateCmd.CommandText = $"""
            SELECT pg_terminate_backend(pg_stat_activity.pid)
            FROM pg_stat_activity
            WHERE pg_stat_activity.datname = '{_databaseName}'
            AND pid <> pg_backend_pid()
            """;
        await terminateCmd.ExecuteNonQueryAsync().ConfigureAwait(false);

        await using var dropCmd = conn.CreateCommand();
        dropCmd.CommandText = $"DROP DATABASE IF EXISTS \"{_databaseName}\"";
        await dropCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    private static SelfCertSetting ResolveSelfCertSetting(IConfiguration configuration)
    {
        var base64 = configuration["SelfCert:Base64"];

        if (!string.IsNullOrEmpty(base64))
            return new SelfCertSetting { Base64 = base64, Password = configuration["SelfCert:Password"] ?? string.Empty };

        return new SelfCertSetting
        {
            Base64 = Convert.ToBase64String(CreateSelfSignedCertBytes()),
            Password = string.Empty
        };
    }

    private static byte[] CreateSelfSignedCertBytes()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);

        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=squid-e2e", rsa,
            System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.RSASignaturePadding.Pkcs1);

        using var cert = request.CreateSelfSigned(
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddYears(1));

        return cert.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx, string.Empty);
    }
}
