using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Serilog;
using Microsoft.AspNetCore.Http;
using Squid.Core.Persistence.Db;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Events;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Jobs;
using Squid.Core.Settings.SelfCert;
using Squid.Core.Settings.System;
using Squid.IntegrationTests.Helpers;

namespace Squid.IntegrationTests.Base;

public partial class TestBase
{
    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => Task.CompletedTask;

    public void Dispose()
    {
        ClearDatabaseRecords();
        ForgetResourceSpaces();
    }

    // Truncation restarts ids, which production never does: the next test's rows reuse ids whose space the process-wide cache remembers.
    private void ForgetResourceSpaces() => CurrentScope.Resolve<IResourceSpaceCache>().Clear();

    // Lets a test class that runs beside log-capturing fixtures keep its sink on the process-wide Log.Logger this base replaces.
    protected virtual void ConfigureLogger(LoggerConfiguration configuration)
    {
    }

    private void RegisterBaseContainer(ContainerBuilder containerBuilder)
    {
        var configuration = new ConfigurationBuilder()
            .SetBasePath(Directory.GetCurrentDirectory())
            .AddJsonFile("appsettings.json", false, true)
            .Build();

        var loggerConfiguration = new LoggerConfiguration()
            .MinimumLevel.Information()
            .Enrich.WithProperty("ApplicationContext", "Squid")
            .Enrich.FromLogContext()
            .WriteTo.Console();

        ConfigureLogger(loggerConfiguration);

        var logger = loggerConfiguration.CreateLogger();

        Log.Logger = logger;

        var isolatedConnectionString = GetIsolatedConnectionString(configuration);

        containerBuilder.RegisterInstance(configuration).As<IConfiguration>().SingleInstance();
        containerBuilder.RegisterModule(new SquidModule(logger, configuration));
        containerBuilder.RegisterType<HttpContextAccessor>()
            .As<IHttpContextAccessor>()
            .SingleInstance();

        containerBuilder.Register(c =>
            {
                var dbContextBuilder = new DbContextOptionsBuilder<SquidDbContext>();
                dbContextBuilder.UseNpgsql(isolatedConnectionString).UseSnakeCaseNamingConvention();
                return new SquidDbContext(dbContextBuilder.Options, new InternalUser(), c.Resolve<IAuditDocumentRegistry>(), c.Resolve<IRequestProvenanceAccessor>());
            })
            .AsSelf()
            .As<DbContext>()
            .AsImplementedInterfaces()
            .InstancePerLifetimeScope();

        containerBuilder.RegisterInstance(ResolveSelfCertSetting(configuration)).AsSelf().SingleInstance();

        containerBuilder.RegisterType<MockSquidBackgroundJobClient>()
            .As<ISquidBackgroundJobClient>()
            .InstancePerLifetimeScope();
    }

    private void RunDbUpIfRequired()
    {
        if (ShouldRunDbUpDatabases.TryGetValue(_databaseName, out _))
            return;

        var configuration = new ConfigurationBuilder()
            .SetBasePath(Directory.GetCurrentDirectory())
            .AddJsonFile("appsettings.json", false, true)
            .Build();

        var isolatedConnectionString = GetIsolatedConnectionString(configuration);

        TestDatabaseNames.SweepLeftoversOnce(isolatedConnectionString);

        new DbUpRunner(isolatedConnectionString).Run();
        ShouldRunDbUpDatabases[_databaseName] = true;

        DropAtProcessExit(isolatedConnectionString);
    }

    /// <summary>The database is unique to this test process, so nothing reuses it after the process ends; drop it then (best effort, the sweep catches what is left).</summary>
    private void DropAtProcessExit(string connectionString)
    {
        var databaseName = _databaseName;

        AppDomain.CurrentDomain.ProcessExit += (_, _) => TestDatabaseNames.DropQuietly(connectionString, databaseName);
    }

    private void ClearDatabaseRecords()
    {
        using var scope = CurrentScope.BeginLifetimeScope();
        var context = scope.Resolve<SquidDbContext>();

        using var connection = context.Database.GetDbConnection();
        connection.Open();

        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT string_agg(quote_ident(tablename), ', ')
            FROM pg_tables
            WHERE schemaname = 'public' AND tablename <> 'schemaversions'
            """;

        var tableList = command.ExecuteScalar() as string;

        if (string.IsNullOrEmpty(tableList)) return;

        using var truncateCommand = connection.CreateCommand();
        truncateCommand.CommandText = $"TRUNCATE TABLE {tableList} RESTART IDENTITY CASCADE";
        truncateCommand.ExecuteNonQuery();
    }

    private string GetIsolatedConnectionString(IConfiguration configuration)
    {
        var baseConnectionString = new SquidConnectionString(configuration).Value;

        // Every test class keeps its own pool for the whole run. Npgsql's default 300s idle lifetime lets finished classes hold their
        // connections, and the sum crosses Postgres's max_connections (100) → "53300: too many clients". Release idle ones quickly.
        var builder = new NpgsqlConnectionStringBuilder(baseConnectionString)
        {
            Database = _databaseName,
            ConnectionIdleLifetime = 2,
            ConnectionPruningInterval = 1
        };

        return builder.ToString();
    }

    private static SelfCertSetting ResolveSelfCertSetting(IConfiguration configuration)
    {
        var base64 = configuration["SelfCert:Base64"];

        if (!string.IsNullOrEmpty(base64))
            return new SelfCertSetting { Base64 = base64, Password = configuration["SelfCert:Password"] ?? string.Empty };

        var envBase64 = Environment.GetEnvironmentVariable("HALIBUT_CERT_BASE64");

        if (!string.IsNullOrEmpty(envBase64))
            return new SelfCertSetting { Base64 = envBase64, Password = Environment.GetEnvironmentVariable("HALIBUT_CERT_PASSWORD") ?? string.Empty };

        return new SelfCertSetting
        {
            Base64 = Convert.ToBase64String(CreateSelfSignedCertBytes()),
            Password = string.Empty
        };
    }

    private static byte[] CreateSelfSignedCertBytes()
    {
        using var rsa = RSA.Create(2048);

        var request = new CertificateRequest(
            "CN=squid-integration-test", rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        using var cert = request.CreateSelfSigned(
            DateTimeOffset.UtcNow,
            DateTimeOffset.UtcNow.AddYears(1));

        return cert.Export(X509ContentType.Pfx, string.Empty);
    }
}
