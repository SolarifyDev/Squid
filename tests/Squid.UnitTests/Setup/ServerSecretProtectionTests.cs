using System.Linq;
using Microsoft.Extensions.Configuration;
using Squid.Core.Setup.Secrets;

namespace Squid.UnitTests.Setup;

/// <summary>
/// The protector the host builds for the secrets it keeps in its own database, before any container exists: only ever from a usable master key, so an
/// install without one keeps starting.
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
}
