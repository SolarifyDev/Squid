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
public class PublishedSecretReplacerIntegrationTests : IntegrationTestBase<PublishedSecretReplacerIntegrationTests>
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

    // ── at rest: with a usable master key the stored row is the envelope ───

    private const string Envelope = "SQUID_ENCRYPTED_V2:";

    private static string MasterKey(byte seed) => Convert.ToBase64String(Enumerable.Range(0, 32).Select(i => (byte)(i + seed)).ToArray());

    private static IConfiguration WithMasterKey(string masterKey, string jwt = KnownPublishedSecrets.PublishedJwtSymmetricKey) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { [SettingPath] = jwt, ["Security:VariableEncryption:MasterKey"] = masterKey }).Build();

    private Task<string> StoredAsync() => ScalarAsync($"SELECT value FROM server_secret WHERE name = '{SettingPath}'");

    private static string Open(string stored, string masterKey) => ServerSecretProtection.TryCreate(WithMasterKey(masterKey)).Unprotect(stored, ServerSecretStore.KdfScope);

    [Fact]
    public async Task WithAMasterKey_TheNewKeyIsStoredAsTheEnvelope_AndNeverAsPlaintext()
    {
        var key = Resolve(WithMasterKey(MasterKey(1)), await ConnectionAsync(), false)[SettingPath];

        var stored = await StoredAsync();

        stored.ShouldStartWith(Envelope);
        stored.ShouldNotContain(key);
        Open(stored, MasterKey(1)).ShouldBe(key);
        key.ShouldNotStartWith(Envelope);
    }

    [Fact]
    public async Task WithAMasterKey_ARestartKeepsTheSameKey_AndTheSameRow()
    {
        var connection = await ConnectionAsync();

        var first = Resolve(WithMasterKey(MasterKey(1)), connection, false)[SettingPath];
        var storedFirst = await StoredAsync();
        var afterRestart = Resolve(WithMasterKey(MasterKey(1)), connection, false)[SettingPath];

        afterRestart.ShouldBe(first);
        (await StoredAsync()).ShouldBe(storedFirst);
    }

    [Fact]
    public async Task LegacyPlaintextRow_IsStillRead_AndSealedInPlaceWithTheSameValue()
    {
        await ExecuteAsync($"INSERT INTO server_secret (name, value) VALUES ('{SettingPath}', 'legacy-plaintext-jwt-key')");

        var key = Resolve(WithMasterKey(MasterKey(1)), await ConnectionAsync(), false)[SettingPath];

        key.ShouldBe("legacy-plaintext-jwt-key", customMessage: "sessions signed with the stored key must stay valid");
        (await StoredAsync()).ShouldStartWith(Envelope);
        Open(await StoredAsync(), MasterKey(1)).ShouldBe("legacy-plaintext-jwt-key");
    }

    [Fact]
    public async Task LegacyPlaintextRow_WithoutAMasterKey_IsLeftExactlyAsItWas()
    {
        await ExecuteAsync($"INSERT INTO server_secret (name, value) VALUES ('{SettingPath}', 'legacy-plaintext-jwt-key')");

        Resolve(Published(), await ConnectionAsync(), false)[SettingPath].ShouldBe("legacy-plaintext-jwt-key");
        (await StoredAsync()).ShouldBe("legacy-plaintext-jwt-key");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-base64!!")]
    [InlineData("AAAA")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    public async Task AnUnusableMasterKey_KeepsTheKeyPlaintext_AndStartupDoesNotThrow(string masterKey)
    {
        var key = Resolve(WithMasterKey(masterKey), await ConnectionAsync(), false)[SettingPath];

        (await StoredAsync()).ShouldBe(key);
    }

    [Fact]
    public async Task ReplicasRacingOnAFreshTable_WithAMasterKey_ConvergeOnOneProtectedKey()
    {
        var connection = await ConnectionAsync();

        var keys = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => Task.Run(() => Resolve(WithMasterKey(MasterKey(1)), connection, false)[SettingPath])));

        keys.Distinct().Count().ShouldBe(1);
        (await ScalarAsync("SELECT count(*) FROM server_secret")).ShouldBe("1");
        Open(await StoredAsync(), MasterKey(1)).ShouldBe(keys[0]);
    }

    [Fact]
    public async Task ReplicasRacingOnALegacyPlaintextRow_AllGetTheStoredKey_AndOneEnvelopeWins()
    {
        await ExecuteAsync($"INSERT INTO server_secret (name, value) VALUES ('{SettingPath}', 'legacy-plaintext-jwt-key')");
        var connection = await ConnectionAsync();

        var keys = await Task.WhenAll(Enumerable.Range(0, 24).Select(_ => Task.Run(() => Resolve(WithMasterKey(MasterKey(1)), connection, false)[SettingPath])));

        keys.ShouldAllBe(k => k == "legacy-plaintext-jwt-key");
        Open(await StoredAsync(), MasterKey(1)).ShouldBe("legacy-plaintext-jwt-key");
    }

    [Fact]
    public async Task WithAMasterKey_TheNewKeyIsNeverWrittenAsPlaintext_NotEvenForAMoment()
    {
        await ExecuteAsync("CREATE TABLE insert_audit (value text); CREATE FUNCTION audit_insert() RETURNS trigger AS $$ BEGIN INSERT INTO insert_audit VALUES (NEW.value); RETURN NEW; END $$ LANGUAGE plpgsql; CREATE TRIGGER audit AFTER INSERT OR UPDATE ON server_secret FOR EACH ROW EXECUTE FUNCTION audit_insert()");

        Resolve(WithMasterKey(MasterKey(1)), await ConnectionAsync(), false);

        (await ScalarAsync("SELECT count(*) FROM insert_audit")).ShouldBe("1");
        (await ScalarAsync("SELECT count(*) FROM insert_audit WHERE value NOT LIKE 'SQUID_ENCRYPTED_V2:%'")).ShouldBe("0");
    }

    [Fact]
    public async Task SealingALegacyRow_NeverOverwritesAnEnvelopeAnotherReplicaWroteFirst()
    {
        await ExecuteAsync($"INSERT INTO server_secret (name, value) VALUES ('{SettingPath}', 'legacy-plaintext-jwt-key')");
        var real = ServerSecretProtection.TryCreate(WithMasterKey(MasterKey(1)));
        var otherReplicasEnvelope = real.Protect("legacy-plaintext-jwt-key", ServerSecretStore.KdfScope);
        var protector = new ProtectorThatLetsAnotherReplicaWinTheSeal(real, () => ExecuteAsync($"UPDATE server_secret SET value = '{otherReplicasEnvelope}'").GetAwaiter().GetResult());

        var key = ServerSecretStore.GetOrCreate(await ConnectionAsync(), SettingPath, () => "unused-proposal", protector);

        key.ShouldBe("legacy-plaintext-jwt-key");
        (await StoredAsync()).ShouldBe(otherReplicasEnvelope, customMessage: "the swap must only replace the plaintext it read");
    }

    private sealed class ProtectorThatLetsAnotherReplicaWinTheSeal(Squid.Core.Services.Security.IAtRestSecretProtector inner, Action otherReplicaSeals) : Squid.Core.Services.Security.IAtRestSecretProtector
    {
        private int _calls;

        // Call 1 seals the proposal for the insert; call 2 is the seal of the plaintext row just read.
        public string Protect(string value, int kdfScope)
        {
            if (++_calls == 2) otherReplicaSeals();

            return inner.Protect(value, kdfScope);
        }

        public string Protect(string value, Squid.Core.Services.Security.EncryptionContext context)
        {
            if (++_calls == 2) otherReplicaSeals();

            return inner.Protect(value, context);
        }

        public Task<string> UnprotectAsync(string value, int kdfScope) => inner.UnprotectAsync(value, kdfScope);

        public Task<string> UnprotectAsync(string value, Squid.Core.Services.Security.EncryptionContext context) => inner.UnprotectAsync(value, context);

        public string Unprotect(string value, int kdfScope) => inner.Unprotect(value, kdfScope);

        public string Unprotect(string value, Squid.Core.Services.Security.EncryptionContext context) => inner.Unprotect(value, context);
    }

    [Fact]
    public async Task AChangedMasterKey_ReplacesTheUnreadableRow_InsteadOfFailingStartup()
    {
        var connection = await ConnectionAsync();
        var oldKey = Resolve(WithMasterKey(MasterKey(1)), connection, false)[SettingPath];

        var newKey = Resolve(WithMasterKey(MasterKey(9)), connection, false)[SettingPath];

        newKey.ShouldNotBe(oldKey);
        Open(await StoredAsync(), MasterKey(9)).ShouldBe(newKey);
        Resolve(WithMasterKey(MasterKey(9)), connection, false)[SettingPath].ShouldBe(newKey);
    }

    [Fact]
    public async Task ARemovedMasterKey_ReplacesTheEnvelope_InsteadOfFailingStartup()
    {
        var connection = await ConnectionAsync();
        Resolve(WithMasterKey(MasterKey(1)), connection, false);

        var key = Resolve(Published(), connection, false)[SettingPath];

        key.ShouldNotStartWith(Envelope);
        (await StoredAsync()).ShouldBe(key);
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
