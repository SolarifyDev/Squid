using System.Linq;
using Microsoft.Extensions.Configuration;
using Squid.Core.Setup.Secrets;
using Squid.Core.Settings.PublishedSecrets;

namespace Squid.UnitTests.Setup;

/// <summary>
/// The protector the host builds for the secrets it keeps in its own database, before any container exists: only ever from a usable master key, so an
/// install without one keeps starting; and the one key generator behind both the database-held replacement and a data-directory install's own key.
/// </summary>
public sealed class ServerSecretProtectionTests
{
    private const string MasterKeyPath = "Security:VariableEncryption:MasterKey";

    private static IConfiguration Configuration(string masterKey) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { [MasterKeyPath] = masterKey }).Build();

    [Fact]
    public void AUsableMasterKey_GivesAProtector_ThatSealsAndOpensAndIsReadBoth()
    {
        var protector = ServerSecretProtection.TryCreate(Configuration(Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray())));

        var sealedValue = protector.Protect("secret", ServerSecretStore.KdfScope);

        sealedValue.ShouldStartWith(Squid.Core.Services.Security.VariableEncryptionService.EncryptionPrefixV3);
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
