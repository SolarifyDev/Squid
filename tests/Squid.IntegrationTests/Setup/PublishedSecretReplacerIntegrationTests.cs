using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Setup.Secrets;
using Squid.Core.Settings.PublishedSecrets;

namespace Squid.IntegrationTests.Setup;

/// <summary>
/// The per-install replacement of a published secret against real Postgres: stored once, shared by every replica that races to create it,
/// stable across restarts, never created for an install that has a secret of its own.
/// </summary>
public class PublishedSecretReplacerIntegrationTests : TestBase
{
    private const string SettingPath = KnownPublishedSecrets.JwtSymmetricKeyPath;
    private const string MigrationScript = "20261203_add_server_secret.sql";
    private const string Unreachable = "Host=127.0.0.1;Port=1;Database=none;Timeout=1;Pooling=false";

    public PublishedSecretReplacerIntegrationTests() : base("PublishedSecrets", "squid_it_published_secrets")
    {
    }

    [Fact]
    public async Task Migration_IsRepeatable_AndKeysTheTableByName()
    {
        await ExecuteAsync(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, DbUpRunner.ScriptFolder, MigrationScript)));

        (await ScalarAsync("SELECT string_agg(a.attname, ',') FROM pg_constraint c JOIN pg_attribute a ON a.attrelid = c.conrelid AND a.attnum = ANY(c.conkey) WHERE c.conrelid = 'server_secret'::regclass AND c.contype = 'p'")).ShouldBe("name");
    }

    [Fact]
    public async Task PublishedKey_IsReplacedByAGeneratedOne_StoredInTheDatabase()
    {
        var replacements = Resolve(Published(), await ConnectionAsync(), isDevelopment: false);

        replacements[SettingPath].ShouldNotBe(KnownPublishedSecrets.PublishedJwtSymmetricKey);
        replacements[SettingPath].Length.ShouldBeGreaterThanOrEqualTo(64);
        (await ScalarAsync($"SELECT value FROM server_secret WHERE name = '{SettingPath}'")).ShouldBe(replacements[SettingPath]);
    }

    [Fact]
    public async Task Restart_KeepsTheSameKey()
    {
        var connection = await ConnectionAsync();

        var first = Resolve(Published(), connection, false)[SettingPath];
        var afterRestart = Resolve(Published(), connection, false)[SettingPath];

        afterRestart.ShouldBe(first);
        (await ScalarAsync("SELECT count(*) FROM server_secret")).ShouldBe("1");
    }

    [Fact]
    public async Task ReplicasRacingAtStartup_ConvergeOnOneKey()
    {
        var connection = await ConnectionAsync();

        var keys = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => Task.Run(() => Resolve(Published(), connection, false)[SettingPath])));

        keys.Distinct().Count().ShouldBe(1);
        (await ScalarAsync("SELECT count(*) FROM server_secret")).ShouldBe("1");
        (await ScalarAsync($"SELECT value FROM server_secret WHERE name = '{SettingPath}'")).ShouldBe(keys[0]);
    }

    [Fact]
    public async Task AKeyAnotherReplicaAlreadyStored_WinsOverANewlyGeneratedOne()
    {
        await ExecuteAsync($"INSERT INTO server_secret (name, value) VALUES ('{SettingPath}', 'stored-by-another-replica')");

        Resolve(Published(), await ConnectionAsync(), false)[SettingPath].ShouldBe("stored-by-another-replica");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task MissingKey_IsGeneratedToo(string configured)
    {
        Resolve(Configured(configured), await ConnectionAsync(), false)[SettingPath].ShouldNotBeNullOrWhiteSpace();
    }

    [Theory]
    [InlineData("short")]
    [InlineData("an-operators-own-long-random-secret-value")]
    public async Task OwnKey_IsNeverTouched_AndTheDatabaseIsNotEvenOpened(string own)
    {
        // An unreachable connection string proves no connection is attempted; the table stays empty on the real database.
        Resolve(Configured(own), Unreachable, false).ShouldBeEmpty();
        (await ScalarAsync("SELECT count(*) FROM server_secret")).ShouldBe("0");
    }

    [Fact]
    public async Task Development_KeepsThePublishedKey_AndStoresNothing()
    {
        Resolve(Published(), Unreachable, isDevelopment: true).ShouldBeEmpty();
        (await ScalarAsync("SELECT count(*) FROM server_secret")).ShouldBe("0");
    }

    [Fact]
    public async Task Development_StillGeneratesAMissingKey()
    {
        Resolve(Configured(null), await ConnectionAsync(), isDevelopment: true)[SettingPath].ShouldNotBeNullOrWhiteSpace();
    }

    private static IReadOnlyDictionary<string, string> Resolve(IConfiguration configuration, string connectionString, bool isDevelopment) => PublishedSecretReplacer.Resolve(configuration, connectionString, isDevelopment);

    private static IConfiguration Published() => Configured(KnownPublishedSecrets.PublishedJwtSymmetricKey);

    private static IConfiguration Configured(string key) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { [SettingPath] = key }).Build();

    private Task<string> ConnectionAsync() => Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(await ConnectionAsync());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<string> ScalarAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(await ConnectionAsync());
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);

        return Convert.ToString(await command.ExecuteScalarAsync());
    }
}
