using System.Security.Cryptography;
using Microsoft.Extensions.Configuration;
using Squid.Core.Services.Authentication.TwoFactor;
using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Core.Services.Security;
using Squid.Core.Settings.Security;

namespace Squid.UnitTests.Services.Authentication.TwoFactor;

public sealed class MfaSecretProtectorTests
{
    private const string SampleTotpSecret = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";

    [Theory]
    [InlineData("V2")]
    [InlineData("V3")]
    public void ProtectAndUnprotect_RoundTripsSecretWithStrongMasterKey(string writeFormat)
    {
        var setting = BuildSecuritySetting(GenerateStrongMasterKey(), writeFormat);
        var protector = CreateProtector(setting);

        protector.IsMasterKeyReady().ShouldBeTrue();
        Should.NotThrow(() => protector.EnsureMasterKeyReady());

        var ciphertext = protector.Protect(SampleTotpSecret, userId: 42);

        ciphertext.ShouldNotBeNullOrWhiteSpace();
        ciphertext.ShouldStartWith(VariableEncryptionService.EncryptionPrefixV3);
        ciphertext.ShouldNotBe(SampleTotpSecret);
        ciphertext.ShouldNotContain(SampleTotpSecret);

        var plaintext = protector.Unprotect(ciphertext, userId: 42);
        plaintext.ShouldBe(SampleTotpSecret);
    }

    [Theory]
    [InlineData("V2")]
    [InlineData("V3")]
    public void Unprotect_CiphertextWithDifferentUserId_ThrowsEvenUnderDefaultV2WriteFormat(string writeFormat)
    {
        var setting = BuildSecuritySetting(GenerateStrongMasterKey(), writeFormat);
        var protector = CreateProtector(setting);

        var ciphertext = protector.Protect(SampleTotpSecret, userId: 42);

        Should.Throw<InvalidOperationException>(() => protector.Unprotect(ciphertext, userId: 99));
    }

    [Fact]
    public void Unprotect_SupportsPersistedV2Ciphertext_AndRejectsLegacyV1Ciphertext()
    {
        var setting = BuildSecuritySetting(GenerateStrongMasterKey(), writeFormat: "V2");
        var encryption = new VariableEncryptionService(setting);
        var protector = CreateProtector(setting);

        var v2Ciphertext = encryption.Encrypt(SampleTotpSecret, new EncryptionContext(EncryptionPurposes.TwoFactorSecret, 42));
        v2Ciphertext.ShouldStartWith(VariableEncryptionService.EncryptionPrefixV2);
        protector.Unprotect(v2Ciphertext, userId: 42).ShouldBe(SampleTotpSecret);

        Should.Throw<InvalidOperationException>(() => protector.Unprotect("SQUID_ENCRYPTED:AAAA", userId: 42));
    }

    [Theory]
    [InlineData(SampleTotpSecret)]
    [InlineData("plaintext-secret")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Unprotect_RefusesPlaintextOrInvalidCiphertext(string invalidCiphertext)
    {
        var setting = BuildSecuritySetting(GenerateStrongMasterKey());
        var protector = CreateProtector(setting);

        Should.Throw<InvalidOperationException>(() => protector.Unprotect(invalidCiphertext, userId: 42));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("not-valid-base64!!!")]
    [InlineData("YWJjZGVmZ2hpamtsbW5vcA==")] // 16 bytes (too short)
    public void MissingOrWeakMasterKey_ReportsNotReadyAndThrowsMfaMasterKeyRequiredException(string rawMasterKey)
    {
        var setting = BuildSecuritySetting(rawMasterKey);
        var encryptionFactoryInvoked = false;
        var protector = new MfaSecretProtector(
            new Lazy<IMasterKeyProvider>(() => new ConfigurationMasterKeyProvider(setting)),
            new Lazy<IVariableEncryptionService>(() =>
            {
                encryptionFactoryInvoked = true;
                return new VariableEncryptionService(setting);
            }));

        protector.IsMasterKeyReady().ShouldBeFalse();
        encryptionFactoryInvoked.ShouldBeFalse();

        Should.Throw<MfaMasterKeyRequiredException>(() => protector.EnsureMasterKeyReady());
        Should.Throw<MfaMasterKeyRequiredException>(() => protector.Protect(SampleTotpSecret, userId: 7));
        Should.Throw<MfaMasterKeyRequiredException>(() => protector.Unprotect("SQUID_ENCRYPTED_V2:AAAA", userId: 7));
        encryptionFactoryInvoked.ShouldBeFalse();
    }

    [Fact]
    public void AllZeroMasterKey_ReportsNotReadyAndThrowsMfaMasterKeyRequiredException()
    {
        var allZeroKey = Convert.ToBase64String(new byte[32]);
        var setting = BuildSecuritySetting(allZeroKey);
        var protector = CreateProtector(setting);

        protector.IsMasterKeyReady().ShouldBeFalse();
        Should.Throw<MfaMasterKeyRequiredException>(() => protector.EnsureMasterKeyReady());
        Should.Throw<MfaMasterKeyRequiredException>(() => protector.Protect(SampleTotpSecret, userId: 7));
    }

    private static string GenerateStrongMasterKey()
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        bytes[0] |= 1; // Ensure non-zero even in degenerate RNG scenarios.
        return Convert.ToBase64String(bytes);
    }

    private static SecuritySetting BuildSecuritySetting(string masterKey, string writeFormat = "V2")
    {
        var data = new Dictionary<string, string>
        {
            ["Security:VariableEncryption:WriteFormat"] = writeFormat
        };

        if (masterKey != null)
            data["Security:VariableEncryption:MasterKey"] = masterKey;

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(data)
            .Build();

        var setting = new SecuritySetting(config);
        if (masterKey == null)
            setting.MasterKey = null;

        return setting;
    }

    private static MfaSecretProtector CreateProtector(SecuritySetting setting)
    {
        return new MfaSecretProtector(
            new Lazy<IMasterKeyProvider>(() => new ConfigurationMasterKeyProvider(setting)),
            new Lazy<IVariableEncryptionService>(() => new VariableEncryptionService(setting)));
    }
}
