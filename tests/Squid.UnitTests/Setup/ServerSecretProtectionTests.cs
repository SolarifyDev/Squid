using System.Linq;
using Microsoft.Extensions.Configuration;
using Squid.Core.Setup.Secrets;
using Squid.Core.Settings.PublishedSecrets;

namespace Squid.UnitTests.Setup;

/// <summary>
/// The protector the host builds for the secrets it keeps in its own database, before any container exists: only ever from a usable master key, so an
/// install without one keeps starting; and the one key generator behind both the database-held replacement and a data-directory install's own key.
/// </summary>
[Collection(Squid.UnitTests.Support.GlobalStateSerialisedCollection.Name)]
public sealed class ServerSecretProtectionTests
{
    private const string MasterKeyPath = "Security:VariableEncryption:MasterKey";

    private static IConfiguration Configuration(string masterKey) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { [MasterKeyPath] = masterKey }).Build();

    [Fact]
    public void AUsableMasterKey_GivesAProtector_ThatSealsAndOpensAndIsReadBoth()
    {
        var protector = ServerSecretProtection.TryCreate(Configuration(Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray())));

        var sealedValue = protector.Protect("secret", ServerSecretStore.KdfScope);

        sealedValue.ShouldStartWith("SQUID_ENCRYPTED_V2:");
        protector.Unprotect(sealedValue, ServerSecretStore.KdfScope).ShouldBe("secret");
        protector.Unprotect("legacy-plain", ServerSecretStore.KdfScope).ShouldBe("legacy-plain");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-base64!!")]
    [InlineData("AAAA")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=")]
    public void AnUnusableMasterKey_GivesNoProtector_AndNeverThrows(string masterKey)
    {
        ServerSecretProtection.TryCreate(Configuration(masterKey)).ShouldBeNull();
    }

    [Fact]
    public void KeyRingWithoutLegacyMasterKey_GivesAProtector_ThatReadsRetiredKeyAndSealsWithActiveKey()
    {
        var key0 = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
        var key1 = Convert.ToBase64String(Enumerable.Range(50, 32).Select(i => (byte)i).ToArray());

        var oldProtector = ServerSecretProtection.TryCreate(Configuration(key0));
        var sealedUnderKey0 = oldProtector.Protect("existing-jwt-key", ServerSecretStore.Context);

        var keyRingConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                [MasterKeyPath] = "",
                ["Security:VariableEncryption:Keys:0"] = key0,
                ["Security:VariableEncryption:Keys:1"] = key1,
                ["Security:VariableEncryption:ActiveKeyId"] = "1",
                ["Security:VariableEncryption:WriteFormat"] = "V3"
            })
            .Build();

        var keyRingProtector = ServerSecretProtection.TryCreate(keyRingConfig);

        keyRingProtector.ShouldNotBeNull("keyring-only config with empty legacy MasterKey must still protect server_secret");
        keyRingProtector.Unprotect(sealedUnderKey0, ServerSecretStore.Context).ShouldBe("existing-jwt-key");

        var sealedUnderKey1 = keyRingProtector.Protect("new-jwt-key", ServerSecretStore.Context);
        sealedUnderKey1.ShouldStartWith("SQUID_ENCRYPTED_V3:");
        keyRingProtector.Unprotect(sealedUnderKey1, ServerSecretStore.Context).ShouldBe("new-jwt-key");
    }

    [Theory]
    [InlineData("Security:VariableEncryption:WriteFormat", "V4")]
    [InlineData("Security:VariableEncryption:MaxBatchParallelism", "0")]
    [InlineData("Security:VariableEncryption:RewrapBatchSize", "0")]
    [InlineData("Security:VariableEncryption:ActiveKeyId", "2")]
    public void InvalidStaticConfiguration_ThrowsInsteadOfReturningNull(string settingPath, string invalidValue)
    {
        var validMasterKey = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                [MasterKeyPath] = validMasterKey,
                [settingPath] = invalidValue
            })
            .Build();

        Should.Throw<InvalidOperationException>(() => ServerSecretProtection.TryCreate(config));
    }

    [Fact]
    public void ExplicitKeyRingWithMalformedRetiredKeyBase64_ThrowsInsteadOfReturningNull()
    {
        var validActiveKey = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Security:VariableEncryption:Keys:0"] = "not-valid-base64!!",
                ["Security:VariableEncryption:Keys:1"] = validActiveKey,
                ["Security:VariableEncryption:ActiveKeyId"] = "1"
            })
            .Build();

        Should.Throw<InvalidOperationException>(() => ServerSecretProtection.TryCreate(config));
    }

    [Fact]
    public void TheDataDirectoryJwtKey_ComesFromTheSameGeneratorAsTheDatabaseReplacement()
    {
        using var dir = new TempDataDirectory();

        var installKey = Convert.FromBase64String(InstallSecrets.GenerateMissing(dir.Configuration())[InstallSecrets.JwtKeyPath]);

        installKey.Length.ShouldBe(KnownPublishedSecrets.Jwt.GeneratedBytes);
        Convert.FromBase64String(KnownPublishedSecrets.Jwt.Generate()).Length.ShouldBe(KnownPublishedSecrets.Jwt.GeneratedBytes);
        KnownPublishedSecrets.Jwt.Generate().ShouldNotBe(KnownPublishedSecrets.Jwt.Generate());
        InstallSecrets.JwtKeyPath.ShouldBe(KnownPublishedSecrets.JwtSymmetricKeyPath);
        KnownPublishedSecrets.All.ShouldContain(KnownPublishedSecrets.Jwt);
    }
}
