using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Moq;
using Shouldly;
using Squid.Core.Halibut.DataStreamStorage;
using Squid.Core.Halibut.RedisQueue.Encryption;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.OctopusImport.Secrets;
using Squid.Core.Services.OctopusImport.SessionFiles;
using Squid.Core.Services.Security;
using Squid.Core.Settings.Security;
using Squid.Core.Setup.Secrets;
using Xunit;

namespace Squid.UnitTests.Services.Security;

/// <summary>
/// Pins the V1/V2/V3 at-rest encryption contracts:
/// <list type="bullet">
///   <item>Expand/contract rollout: default writes emit V2; <c>WriteFormat=V3</c> opts into per-payload HKDF-SHA256 V3; reads accept V1, V2, and V3.</item>
///   <item>V3 envelope format: <c>version(1) || keyId(4 BE) || salt(16) || nonce(12) || tag(16) || ciphertext</c>, with purpose &amp; scope bound in HKDF info and AAD.</item>
///   <item>Keyring rotation (<c>IMasterKeyProvider</c>), weak-key V2 stretching fallback, and startup configuration validation.</item>
/// </list>
/// </summary>
[Collection(Squid.UnitTests.Support.GlobalStateSerialisedCollection.Name)]
public sealed class VariableEncryptionServiceB10Tests
{
    [Fact]
    public void EncryptionPrefixes_AndConstants_PinnedLiterals()
    {
        VariableEncryptionService.EncryptionPrefixV2.ShouldBe("SQUID_ENCRYPTED_V2:");
        VariableEncryptionService.EncryptionPrefixV3.ShouldBe("SQUID_ENCRYPTED_V3:");
        VariableEncryptionService.EnvelopeVersionV3.ShouldBe((byte)1);
        VariableEncryptionService.Pbkdf2IterationsV2.ShouldBeGreaterThanOrEqualTo(600_000,
            customMessage: "OWASP 2023 PBKDF2-SHA256 recommendation; lowering past this requires explicit re-evaluation.");
        VariableEncryptionService.SaltSizeBytesV2.ShouldBe(16);
        VariableEncryptionService.SaltSizeBytesV3.ShouldBe(16);
    }

    // ── #1: Expand/contract rollout (default V2, opt-in V3, mixed-version reads) ──

    [Fact]
    public void DefaultWriteFormat_IsV2_ForSafeRollingUpgrade()
    {
        var service = MakeService();

        var encrypted = service.EncryptAsync("rollout-secret", variableSetId: 42);

        encrypted.ShouldStartWith(VariableEncryptionService.EncryptionPrefixV2,
            customMessage: "stage-1 rollout must default to V2 writes so old pods and rollbacks remain readable.");
        service.Decrypt(encrypted, variableSetId: 42).ShouldBe("rollout-secret");
    }

    [Theory]
    [InlineData("simple-secret")]
    [InlineData("")]
    [InlineData("multi-line\nsecret\nwith\nnewlines")]
    [InlineData("unicode: 你好 🔐 deployment")]
    [InlineData("80-char-payload-hits-multiple-aes-blocks-0123456789ABCDEF0123456789ABCDEF")]
    public async Task EncryptThenDecrypt_V3OptIn_RoundtripsExactly(string plaintext)
    {
        var service = MakeService(writeFormat: "V3");

        var encrypted = service.EncryptAsync(plaintext, variableSetId: 42);

        if (string.IsNullOrEmpty(plaintext))
        {
            encrypted.ShouldBe(plaintext);
            return;
        }

        encrypted.ShouldStartWith(VariableEncryptionService.EncryptionPrefixV3);
        (await service.DecryptAsync(encrypted, variableSetId: 42)).ShouldBe(plaintext);
    }

    [Fact]
    public async Task V2Writer_AndV3CapableReader_RoundTripEveryProtectorPurpose()
    {
        var v2Writer = MakeService(writeFormat: "V2");
        var v3Reader = MakeService(writeFormat: "V3");

        // 1. Variable
        var variableCipher = v2Writer.Encrypt("var-secret", new EncryptionContext(EncryptionPurposes.Variable, 11));
        variableCipher.ShouldStartWith(VariableEncryptionService.EncryptionPrefixV2);
        v3Reader.Decrypt(variableCipher, new EncryptionContext(EncryptionPurposes.Variable, 11)).ShouldBe("var-secret");

        // 2. AtRestSecretProtector scope 0 purposes (accounts, certs, feeds, endpoints, step properties, prompted forms, package stores, secret slots, server secret)
        var v2Protector = new AtRestSecretProtector(v2Writer);
        var v3Protector = new AtRestSecretProtector(v3Reader);
        foreach (var purpose in new[]
        {
            EncryptionPurposes.AccountCredentials,
            EncryptionPurposes.CertificatePassword,
            EncryptionPurposes.CertificateData,
            EncryptionPurposes.FeedPassword,
            EncryptionPurposes.EndpointSecret,
            EncryptionPurposes.StepProperty,
            EncryptionPurposes.PromptedForm,
            EncryptionPurposes.PackageStore,
            EncryptionPurposes.SecretSlot,
            EncryptionPurposes.ServerSecret,
            EncryptionPurposes.AssistantModel,
            EncryptionPurposes.AppSourceToken
        })
        {
            var ctx = new EncryptionContext(purpose, 0);
            var protectedVal = v2Protector.Protect($"secret-{purpose}", ctx);
            protectedVal.ShouldStartWith(VariableEncryptionService.EncryptionPrefixV2);
            (await v3Protector.UnprotectAsync(protectedVal, ctx)).ShouldBe($"secret-{purpose}");
            v3Protector.Unprotect(protectedVal, ctx).ShouldBe($"secret-{purpose}");
        }

        // 3. DataStream key protector
        var dsWriter = new DataStreamKeyProtector(new Lazy<IVariableEncryptionService>(() => v2Writer));
        var dsReader = new DataStreamKeyProtector(new Lazy<IVariableEncryptionService>(() => v3Reader));
        var dsKey = dsWriter.NewKey();
        var dsWrapped = dsWriter.Wrap(dsKey);
        dsWrapped.ShouldStartWith(VariableEncryptionService.EncryptionPrefixV2);
        dsReader.Unwrap(dsWrapped, Guid.NewGuid()).ShouldBe(dsKey);

        // 4. Redis Halibut queue message key protector
        var qWriter = new QueueMessageKeyProtector(new Lazy<IVariableEncryptionService>(() => v2Writer));
        var qReader = new QueueMessageKeyProtector(new Lazy<IVariableEncryptionService>(() => v3Reader));
        var qKey = RandomNumberGenerator.GetBytes(QueueMessageEnvelope.KeyBytes);
        var qWrapped = qWriter.Wrap(qKey);
        qWrapped.ShouldStartWith(VariableEncryptionService.EncryptionPrefixV2);
        qReader.Unwrap(qWrapped).ShouldBe(qKey);

        // 5. Octopus session file key
        var sfKey = OctopusImportSessionFileKeys.NewKey();
        var sfWrapped = OctopusImportSessionFileKeys.Wrap(v2Writer, sfKey);
        sfWrapped.ShouldStartWith(VariableEncryptionService.EncryptionPrefixV2);
        OctopusImportSessionFileKeys.UnwrapOrNull(v3Reader, sfWrapped).ShouldBe(sfKey);

        // 6. Octopus export password (direct envelope check via Encrypt/Decrypt with PurposeTag)
        var exportWrapped = v2Writer.Encrypt(
            OctopusImportExportSecretStore.PurposeTag + "export-pw",
            new EncryptionContext(EncryptionPurposes.OctopusExportPassword, OctopusImportExportSecretStore.ExportPasswordKdfScope));
        exportWrapped.ShouldStartWith(VariableEncryptionService.EncryptionPrefixV2);
        v3Reader.Decrypt(exportWrapped, new EncryptionContext(EncryptionPurposes.OctopusExportPassword, OctopusImportExportSecretStore.ExportPasswordKdfScope))
            .ShouldBe(OctopusImportExportSecretStore.PurposeTag + "export-pw");

        // 7. Reverse rolling-upgrade direction: V3 writer -> default-V2 reader (same release binary before flipping WriteFormat=V3 everywhere).
        var v3ProtectorOnly = new AtRestSecretProtector(v3Reader);
        var v2ReaderProtector = new AtRestSecretProtector(v2Writer);
        var v3Secret = v3ProtectorOnly.Protect("canary-v3-secret", new EncryptionContext(EncryptionPurposes.ServerSecret, 0));
        v3Secret.ShouldStartWith(VariableEncryptionService.EncryptionPrefixV3);
        v2ReaderProtector.Unprotect(v3Secret, new EncryptionContext(EncryptionPurposes.ServerSecret, 0)).ShouldBe("canary-v3-secret");
        (await v2ReaderProtector.UnprotectAsync(v3Secret, new EncryptionContext(EncryptionPurposes.ServerSecret, 0))).ShouldBe("canary-v3-secret");

        var qV3Writer = new QueueMessageKeyProtector(new Lazy<IVariableEncryptionService>(() => v3Reader));
        var qV2Reader = new QueueMessageKeyProtector(new Lazy<IVariableEncryptionService>(() => v2Writer));
        var qV3Wrapped = qV3Writer.Wrap(qKey);
        qV3Wrapped.ShouldStartWith(VariableEncryptionService.EncryptionPrefixV3);
        qV2Reader.Unwrap(qV3Wrapped).ShouldBe(qKey);
    }

    [Fact]
    public void EncryptTwice_SamePlaintext_ProducesDifferentCiphertexts()
    {
        var v2 = MakeService(writeFormat: "V2");
        v2.EncryptAsync("same-secret", 7).ShouldNotBe(v2.EncryptAsync("same-secret", 7));

        var v3 = MakeService(writeFormat: "V3");
        v3.EncryptAsync("same-secret", 7).ShouldNotBe(v3.EncryptAsync("same-secret", 7));
    }

    // ── #1 & #7: Startup validation (IStartable) ──────────────────────────────

    [Theory]
    [InlineData("WriteFormat", "V99")]
    [InlineData("WriteFormat", "V1")]
    [InlineData("MaxBatchParallelism", "0")]
    [InlineData("MaxBatchParallelism", "-2")]
    [InlineData("RewrapBatchSize", "0")]
    [InlineData("RewrapBatchDelayMs", "-1")]
    [InlineData("RewrapMaxVariablesPerRun", "0")]
    [InlineData("ActiveKeyId", "-1")]
    [InlineData("ActiveKeyId", "2")]
    public void StartupCheck_InvalidConfiguration_FailsAtBoot(string key, string value)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Security:VariableEncryption:MasterKey"] = Convert.ToBase64String(GetTestMasterKey()),
                [$"Security:VariableEncryption:{key}"] = value
            })
            .Build();
        var check = new VariableEncryptionStartupCheck(new SecuritySetting(config));

        Should.Throw<InvalidOperationException>(() => check.Start());
    }

    [Fact]
    public void StartupCheck_NonIntegerKeyRingIdOrMissingActiveKey_FailsAtBoot()
    {
        var badKeyIdConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Security:VariableEncryption:Keys:not-a-number"] = Convert.ToBase64String(GetTestMasterKey())
            })
            .Build();
        Should.Throw<InvalidOperationException>(() => new VariableEncryptionStartupCheck(new SecuritySetting(badKeyIdConfig)).Start());

        foreach (var nonCanonical in new[] { "00", "+0", " 1 " })
        {
            var nonCanonicalConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    [$"Security:VariableEncryption:Keys:{nonCanonical}"] = Convert.ToBase64String(GetTestMasterKey())
                })
                .Build();
            Should.Throw<InvalidOperationException>(() => new VariableEncryptionStartupCheck(new SecuritySetting(nonCanonicalConfig)).Start());
        }

        var missingActiveConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Security:VariableEncryption:Keys:1"] = Convert.ToBase64String(GetTestMasterKey()),
                ["Security:VariableEncryption:ActiveKeyId"] = "2"
            })
            .Build();
        Should.Throw<InvalidOperationException>(() => new VariableEncryptionStartupCheck(new SecuritySetting(missingActiveConfig)).Start());
    }

    [Fact]
    public void StartupCheck_ValidDefaultAndKeyRingConfigurations_PassAtBoot()
    {
        var emptyDefault = new ConfigurationBuilder().Build();
        Should.NotThrow(() => new VariableEncryptionStartupCheck(new SecuritySetting(emptyDefault)).Start(),
            customMessage: "empty committed appsettings must still pass boot check; MasterKey strictness runs on first scoped use.");

        var validKeyRing = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Security:VariableEncryption:WriteFormat"] = "V3",
                ["Security:VariableEncryption:MaxBatchParallelism"] = "4",
                ["Security:VariableEncryption:Keys:0"] = Convert.ToBase64String(GetTestMasterKey(1)),
                ["Security:VariableEncryption:Keys:1"] = Convert.ToBase64String(GetTestMasterKey(2)),
                ["Security:VariableEncryption:ActiveKeyId"] = "1",
                ["Security:VariableEncryption:RewrapBatchSize"] = "25",
                ["Security:VariableEncryption:RewrapBatchDelayMs"] = "50"
            })
            .Build();
        Should.NotThrow(() => new VariableEncryptionStartupCheck(new SecuritySetting(validKeyRing)).Start());
    }

    // ── #4: Known-Answer Test (KAT), Keyring Rotation, & IMasterKeyProvider ───

    [Fact]
    public void V3_KnownAnswerTest_PinsExactBinaryLayoutAndCryptoDerivation()
    {
        // Deterministic inputs to pin V3 wire format: version(1) || keyId(4 BE) || salt(16) || nonce(12) || tag(16) || ciphertext(var)
        var masterKey = GetTestMasterKey(1);
        const int keyId = 7;
        const string purpose = EncryptionPurposes.Variable;
        const int scopeId = 42;
        const string plaintext = "known-answer-secret";

        var salt = Enumerable.Range(0x10, 16).Select(i => (byte)i).ToArray();
        var nonce = Enumerable.Range(0xA0, 12).Select(i => (byte)i).ToArray();
        var purposeBytes = Encoding.UTF8.GetBytes(purpose);
        var plainBytes = Encoding.UTF8.GetBytes(plaintext);

        // Manually derive RFC 5869 HKDF-SHA256 + AES-256-GCM independently from the service's encrypt method.
        var expectedInfo = new byte["Squid.AtRest.AES256GCM.v3\0".Length + 2 + purposeBytes.Length + 4];
        var offset = 0;
        Encoding.UTF8.GetBytes("Squid.AtRest.AES256GCM.v3\0").CopyTo(expectedInfo, offset);
        offset += "Squid.AtRest.AES256GCM.v3\0".Length;
        BinaryPrimitives.WriteUInt16BigEndian(expectedInfo.AsSpan(offset, 2), (ushort)purposeBytes.Length);
        offset += 2;
        purposeBytes.CopyTo(expectedInfo, offset);
        offset += purposeBytes.Length;
        BinaryPrimitives.WriteInt32BigEndian(expectedInfo.AsSpan(offset, 4), scopeId);

        var expectedAad = new byte["Squid.AtRest.v3\0".Length + 1 + 4 + 2 + purposeBytes.Length + 4];
        offset = 0;
        Encoding.UTF8.GetBytes("Squid.AtRest.v3\0").CopyTo(expectedAad, offset);
        offset += "Squid.AtRest.v3\0".Length;
        expectedAad[offset++] = 1;
        BinaryPrimitives.WriteInt32BigEndian(expectedAad.AsSpan(offset, 4), keyId);
        offset += 4;
        BinaryPrimitives.WriteUInt16BigEndian(expectedAad.AsSpan(offset, 2), (ushort)purposeBytes.Length);
        offset += 2;
        purposeBytes.CopyTo(expectedAad, offset);
        offset += purposeBytes.Length;
        BinaryPrimitives.WriteInt32BigEndian(expectedAad.AsSpan(offset, 4), scopeId);

        var derivedKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, 32, salt, expectedInfo);
        var ciphertext = new byte[plainBytes.Length];
        var tag = new byte[16];
        using (var aes = new AesGcm(derivedKey, 16))
            aes.Encrypt(nonce, plainBytes, ciphertext, tag, expectedAad);

        var envelope = new byte[1 + 4 + 16 + 12 + 16 + ciphertext.Length];
        envelope[0] = 1;
        BinaryPrimitives.WriteInt32BigEndian(envelope.AsSpan(1, 4), keyId);
        salt.CopyTo(envelope, 5);
        nonce.CopyTo(envelope, 21);
        tag.CopyTo(envelope, 33);
        ciphertext.CopyTo(envelope, 49);

        var katCiphertext = $"{VariableEncryptionService.EncryptionPrefixV3}{Convert.ToBase64String(envelope)}";
        envelope.Length.ShouldBe(VariableEncryptionService.HeaderSizeBytesV3 + plainBytes.Length);

        var service = MakeKeyRingService(activeKeyId: keyId, writeFormat: "V3", keys: new Dictionary<int, byte[]> { [keyId] = masterKey });
        service.Decrypt(katCiphertext, new EncryptionContext(purpose, scopeId)).ShouldBe(plaintext);

        // Tampering version, keyId, salt, nonce, tag, or ciphertext must fail.
        foreach (var position in new[] { 0, 4, 5, 21, 33, 49 })
        {
            var tampered = envelope.ToArray();
            tampered[position] ^= 0x40;
            var corrupted = $"{VariableEncryptionService.EncryptionPrefixV3}{Convert.ToBase64String(tampered)}";

            Should.Throw<InvalidOperationException>(() => service.Decrypt(corrupted, new EncryptionContext(purpose, scopeId)));
        }
    }

    [Fact]
    public void KeyRingRotation_DecryptsRetiredKeyV3AndLegacyV1V2_AndRejectsUnknownKeyId()
    {
        var key0 = GetTestMasterKey(1);
        var key1 = GetTestMasterKey(50);

        var oldService = MakeKeyRingService(activeKeyId: 0, writeFormat: "V3", keys: new Dictionary<int, byte[]> { [0] = key0 });
        var v3WithKey0 = oldService.Encrypt("rotated-v3", new EncryptionContext(EncryptionPurposes.Variable, 9));
        var v2WithKey0 = MakeService(writeFormat: "V2").EncryptAsync("rotated-v2", 9);
        var v1WithKey0 = ConstructV1Envelope("rotated-v1", 9, key0);

        var rotatedService = MakeKeyRingService(
            activeKeyId: 1,
            writeFormat: "V3",
            keys: new Dictionary<int, byte[]> { [0] = key0, [1] = key1 });

        var v3WithKey1 = rotatedService.Encrypt("fresh-v3", new EncryptionContext(EncryptionPurposes.Variable, 9));

        rotatedService.Decrypt(v3WithKey1, new EncryptionContext(EncryptionPurposes.Variable, 9)).ShouldBe("fresh-v3");
        rotatedService.Decrypt(v3WithKey0, new EncryptionContext(EncryptionPurposes.Variable, 9)).ShouldBe("rotated-v3");
        rotatedService.Decrypt(v2WithKey0, new EncryptionContext(EncryptionPurposes.Variable, 9)).ShouldBe("rotated-v2");
        rotatedService.Decrypt(v1WithKey0, new EncryptionContext(EncryptionPurposes.Variable, 9)).ShouldBe("rotated-v1");

        rotatedService.IsCurrentFormatAndKey(v3WithKey1).ShouldBeTrue();
        rotatedService.IsCurrentFormatAndKey(v3WithKey0).ShouldBeFalse("retired keyId must be flagged for rewrap");
        rotatedService.IsCurrentFormatAndKey(v2WithKey0).ShouldBeFalse();
        rotatedService.IsCurrentFormatAndKey(v1WithKey0).ShouldBeFalse();

        // Service without key0 must reject ciphertext stamped with unknown keyId 0.
        var key1OnlyService = MakeKeyRingService(activeKeyId: 1, writeFormat: "V3", keys: new Dictionary<int, byte[]> { [1] = key1 });
        Should.Throw<InvalidOperationException>(() => key1OnlyService.Decrypt(v3WithKey0, new EncryptionContext(EncryptionPurposes.Variable, 9)));

        // When Keys is explicitly configured without key 0, a stale legacy MasterKey must NOT resurrect key 0.
        var retiredKey0Config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Security:VariableEncryption:MasterKey"] = Convert.ToBase64String(key0),
                ["Security:VariableEncryption:Keys:1"] = Convert.ToBase64String(key1),
                ["Security:VariableEncryption:ActiveKeyId"] = "1",
                ["Security:VariableEncryption:WriteFormat"] = "V3"
            })
            .Build();
        var retiredKey0Service = new VariableEncryptionService(new SecuritySetting(retiredKey0Config));
        Should.Throw<InvalidOperationException>(() => retiredKey0Service.Decrypt(v3WithKey0, new EncryptionContext(EncryptionPurposes.Variable, 9)));
    }

    [Fact]
    public void KeyRingRotation_FromWeakLegacyKeyToStrongActiveKey_SucceedsUnderStrictEnforcement()
    {
        var weakOldKey = new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 };
        var strongNewKey = GetTestMasterKey(88);

        var envVar = VariableEncryptionService.EnforcementEnvVar;
        var prior = System.Environment.GetEnvironmentVariable(envVar);
        string v2UnderWeakKey;
        System.Environment.SetEnvironmentVariable(envVar, "off");
        try
        {
            var oldConfig = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["Security:VariableEncryption:MasterKey"] = Convert.ToBase64String(weakOldKey),
                    ["Security:VariableEncryption:WriteFormat"] = "V2"
                })
                .Build();
            v2UnderWeakKey = new VariableEncryptionService(new SecuritySetting(oldConfig)).EncryptAsync("legacy-weak-secret", 5);
        }
        finally
        {
            System.Environment.SetEnvironmentVariable(envVar, "strict");
        }

        try
        {
            var rotationService = MakeKeyRingService(
                activeKeyId: 1,
                writeFormat: "V3",
                keys: new Dictionary<int, byte[]> { [0] = weakOldKey, [1] = strongNewKey });

            rotationService.Decrypt(v2UnderWeakKey, 5).ShouldBe("legacy-weak-secret");
            var upgraded = rotationService.Encrypt("legacy-weak-secret", new EncryptionContext(EncryptionPurposes.Variable, 5));
            upgraded.ShouldStartWith(VariableEncryptionService.EncryptionPrefixV3);
            rotationService.Decrypt(upgraded, new EncryptionContext(EncryptionPurposes.Variable, 5)).ShouldBe("legacy-weak-secret");
        }
        finally
        {
            System.Environment.SetEnvironmentVariable(envVar, prior);
        }
    }

    [Fact]
    public void KeyRingActiveKeyValidationError_NamesResolvedKeysConfigPath()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Security:VariableEncryption:Keys:3"] = Convert.ToBase64String(new byte[] { 1, 2, 3, 4 }),
                ["Security:VariableEncryption:ActiveKeyId"] = "3"
            })
            .Build();

        var ex = Should.Throw<InvalidOperationException>(() => new VariableEncryptionService(new SecuritySetting(config)));
        ex.Message.ShouldContain("Security:VariableEncryption:Keys:3");
    }

    [Fact]
    public void CustomMasterKeyProviderSeam_IsUsedForEncryptAndDecrypt()
    {
        var provider = new Mock<IMasterKeyProvider>();
        var entry = new MasterKeyEntry(keyId: 42, keyMaterial: GetTestMasterKey(99), isStrongKey: true);
        provider.Setup(p => p.GetActiveKey()).Returns(entry);
        provider.Setup(p => p.GetKey(42)).Returns(entry);
        provider.Setup(p => p.GetAllKeys()).Returns([entry]);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string> { ["Security:VariableEncryption:WriteFormat"] = "V3" })
            .Build();
        var service = new VariableEncryptionService(new SecuritySetting(config), provider.Object);

        var cipher = service.Encrypt("kms-backed-secret", new EncryptionContext(EncryptionPurposes.AccountCredentials, 0));
        service.Decrypt(cipher, new EncryptionContext(EncryptionPurposes.AccountCredentials, 0)).ShouldBe("kms-backed-secret");
        service.IsCurrentFormatAndKey(cipher).ShouldBeTrue();
    }

    // ── #5 & #8: Purpose binding & cross-variable-set copy guard ──────────────

    [Fact]
    public void V3_PurposeBinding_RejectsDecryptUnderDifferentPurpose()
    {
        var service = MakeService(writeFormat: "V3");
        var accountCipher = service.Encrypt("account-secret", new EncryptionContext(EncryptionPurposes.AccountCredentials, 0));

        service.Decrypt(accountCipher, new EncryptionContext(EncryptionPurposes.AccountCredentials, 0)).ShouldBe("account-secret");
        Should.Throw<InvalidOperationException>(() =>
            service.Decrypt(accountCipher, new EncryptionContext(EncryptionPurposes.FeedPassword, 0)));
        Should.Throw<InvalidOperationException>(() =>
            service.Decrypt(accountCipher, new EncryptionContext(EncryptionPurposes.CertificatePassword, 0)));

        // Certificate columns have distinct purposes so CertificateData cannot be swapped into Password or vice versa.
        var certPasswordCipher = service.Encrypt("pfx-pass", new EncryptionContext(EncryptionPurposes.CertificatePassword, 0));
        Should.Throw<InvalidOperationException>(() =>
            service.Decrypt(certPasswordCipher, new EncryptionContext(EncryptionPurposes.CertificateData, 0)));
    }

    [Fact]
    public void V3_VariableSetScopeBinding_CopyingCiphertextToAnotherSetFailsDecryptAndRequiresReEncrypt()
    {
        var service = MakeService(writeFormat: "V3");
        var setACipher = service.Encrypt("project-a-secret", new EncryptionContext(EncryptionPurposes.Variable, 100));

        service.Decrypt(setACipher, new EncryptionContext(EncryptionPurposes.Variable, 100)).ShouldBe("project-a-secret");
        Should.Throw<InvalidOperationException>(() =>
            service.Decrypt(setACipher, new EncryptionContext(EncryptionPurposes.Variable, 200)));
    }

    // ── #6: Weak keys fall back to V2 PBKDF2 stretching ───────────────────────

    [Theory]
    [InlineData("short-key", 8, (byte)1)]
    [InlineData("all-zero-key", 32, (byte)0)]
    public void WeakMasterKey_UnderWarnOptOut_FallsBackToV2EvenWhenWriteFormatIsV3(string _, int keyLength, byte fillByte)
    {
        var weakKey = new byte[keyLength];
        Array.Fill(weakKey, fillByte);
        var envVar = VariableEncryptionService.EnforcementEnvVar;
        var prior = System.Environment.GetEnvironmentVariable(envVar);
        System.Environment.SetEnvironmentVariable(envVar, "warn");
        try
        {
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["Security:VariableEncryption:MasterKey"] = Convert.ToBase64String(weakKey),
                    ["Security:VariableEncryption:WriteFormat"] = "V3"
                })
                .Build();
            var service = new VariableEncryptionService(new SecuritySetting(config));

            var encrypted = service.Encrypt("weak-key-secret", new EncryptionContext(EncryptionPurposes.Variable, 7));

            encrypted.ShouldStartWith(VariableEncryptionService.EncryptionPrefixV2,
                customMessage: "weak keys (< 32 bytes or all-zero) must keep PBKDF2-600k stretching instead of emitting HKDF-only V3.");
            service.Decrypt(encrypted, new EncryptionContext(EncryptionPurposes.Variable, 7)).ShouldBe("weak-key-secret");
        }
        finally
        {
            System.Environment.SetEnvironmentVariable(envVar, prior);
        }
    }

    // ── Legacy V1 / V2 compatibility & layout ─────────────────────────────────

    [Fact]
    public async Task DecryptV1Ciphertext_PostPhase8Service_StillReadable()
    {
        var service = MakeService(writeFormat: "V3");
        var v1Envelope = ConstructV1Envelope("legacy-payload", variableSetId: 100, masterKey: GetTestMasterKey());

        (await service.DecryptAsync(v1Envelope, variableSetId: 100)).ShouldBe("legacy-payload");
    }

    [Fact]
    public void IsValidEncryptedValue_RecognisesV1V2AndV3_AndIsModernEnvelopeExcludesV1()
    {
        var v3Service = MakeService(writeFormat: "V3");
        var v2Service = MakeService(writeFormat: "V2");

        var v3 = v3Service.EncryptAsync("test", variableSetId: 1);
        var v2 = v2Service.EncryptAsync("test", variableSetId: 1);
        var v1 = ConstructV1Envelope("test", variableSetId: 1, masterKey: GetTestMasterKey());

        v3Service.IsValidEncryptedValue(v3).ShouldBeTrue();
        v3Service.IsValidEncryptedValue(v2).ShouldBeTrue();
        v3Service.IsValidEncryptedValue(v1).ShouldBeTrue();
        v3Service.IsValidEncryptedValue("plaintext-not-encrypted").ShouldBeFalse();
        v3Service.IsValidEncryptedValue("").ShouldBeFalse();
        v3Service.IsValidEncryptedValue(null).ShouldBeFalse();

        VariableEncryptionService.IsModernEnvelope(v3).ShouldBeTrue();
        VariableEncryptionService.IsModernEnvelope(v2).ShouldBeTrue();
        VariableEncryptionService.IsModernEnvelope(v1).ShouldBeFalse();
        VariableEncryptionService.IsModernEnvelope("plaintext-not-encrypted").ShouldBeFalse();
        VariableEncryptionService.IsModernEnvelope("").ShouldBeFalse();
        VariableEncryptionService.IsModernEnvelope(null).ShouldBeFalse();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(42)]
    public void V3SqlPrefixes_MatchAllActiveKeyEnvelopesAndZeroAdjacentKeys(int activeKeyId)
    {
        var keyA = GetTestMasterKey(1);
        var keyB = GetTestMasterKey(2);
        var active = MakeKeyRingService(activeKeyId, "V3", new Dictionary<int, byte[]> { [activeKeyId] = keyA });
        var adjacent = MakeKeyRingService(activeKeyId + 1, "V3", new Dictionary<int, byte[]> { [activeKeyId + 1] = keyB });
        var prefixes = active.GetCurrentEnvelopeSqlPrefixes();

        prefixes.Count.ShouldBe(4);
        for (var i = 0; i < 64; i++)
        {
            var currentCipher = active.Encrypt($"secret-{i}", new EncryptionContext(EncryptionPurposes.Variable, 1));
            prefixes.Any(p => currentCipher.StartsWith(p, StringComparison.Ordinal)).ShouldBeTrue();

            var adjacentCipher = adjacent.Encrypt($"secret-{i}", new EncryptionContext(EncryptionPurposes.Variable, 1));
            prefixes.Any(p => adjacentCipher.StartsWith(p, StringComparison.Ordinal)).ShouldBeFalse();
        }

        var v2Cipher = MakeService(writeFormat: "V2").EncryptAsync("v2", 1);
        prefixes.Any(p => v2Cipher.StartsWith(p, StringComparison.Ordinal)).ShouldBeFalse();
    }

    [Fact]
    public void IsCurrentFormatAndKey_RejectsTruncatedV3EnvelopeWithValidHeader()
    {
        var service = MakeService(writeFormat: "V3");
        // Valid 6-byte header (version=1, keyId=0, salt[0]=0) but truncated below 49-byte minimum envelope.
        var truncated = $"{VariableEncryptionService.EncryptionPrefixV3}{Convert.ToBase64String(new byte[] { 1, 0, 0, 0, 0, 0 })}";

        service.IsCurrentFormatAndKey(truncated).ShouldBeFalse();
    }

    [Fact]
    public void DefaultBatchParallelism_CapsAtFourOrProcessorCount()
    {
        var service = MakeService(maxBatchParallelism: null, writeFormat: "V3");

        service.ResolveBatchParallelism().ShouldBe(Math.Max(1, Math.Min(System.Environment.ProcessorCount, 4)));
    }

    [Fact]
    public void V2EnvelopeLayout_PrefixSaltNonceTagCiphertext()
    {
        var service = MakeService(writeFormat: "V2");
        const string plaintext = "layout-pin-test";

        var encrypted = service.EncryptAsync(plaintext, variableSetId: 1);
        var envelope = Convert.FromBase64String(encrypted[VariableEncryptionService.EncryptionPrefixV2.Length..]);

        envelope.Length.ShouldBe(16 + 12 + 16 + Encoding.UTF8.GetByteCount(plaintext));
    }

    // ── Batch operations & cross-set parallel decrypt (#7) ────────────────────

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    [InlineData(4)]
    public async Task BatchEncryptAndDecrypt_MixedVariables_PreservesOrderMetadataAndRoundTrips(int? maxBatchParallelism)
    {
        var service = MakeService(maxBatchParallelism, writeFormat: "V3");
        var created = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);
        var variables = new List<Variable>
        {
            new() { Id = 10, VariableSetId = 7, Name = "Secret1", IsSensitive = true, Value = "first-secret", CreatedDate = created, CreatedBy = 5 },
            new() { Id = 20, VariableSetId = 7, Name = "Plain", IsSensitive = false, Value = "public-value" },
            new() { Id = 30, VariableSetId = 7, Name = "EmptySecret", IsSensitive = true, Value = "" },
            new() { Id = 40, VariableSetId = 7, Name = "Secret2", IsSensitive = true, Value = "first-secret" },
            new() { Id = 50, VariableSetId = 7, Name = "NullSecret", IsSensitive = true, Value = null },
            new() { Id = 60, VariableSetId = 7, Name = "Secret3", IsSensitive = true, Value = "unicode-🔐" }
        };
        var originalValues = variables.Select(v => v.Value).ToArray();

        var encrypted = await service.EncryptSensitiveVariablesAsync(variables, 7);

        encrypted.Select(v => v.Id).ShouldBe(variables.Select(v => v.Id));
        variables.Select(v => v.Value).ShouldBe(originalValues);
        encrypted[0].CreatedDate.ShouldBe(created);
        encrypted[0].CreatedBy.ShouldBe(5);
        encrypted[0].Value.ShouldStartWith(VariableEncryptionService.EncryptionPrefixV3);
        encrypted[1].Value.ShouldBe("public-value");
        encrypted[2].Value.ShouldBe("");
        encrypted[3].Value.ShouldStartWith(VariableEncryptionService.EncryptionPrefixV3);
        encrypted[3].Value.ShouldNotBe(encrypted[0].Value);
        encrypted[4].Value.ShouldBeNull();
        encrypted[5].Value.ShouldStartWith(VariableEncryptionService.EncryptionPrefixV3);

        var v2Ciphertext = MakeService(writeFormat: "V2").EncryptAsync("v2-secret", 7);
        var decryptInput = new List<Variable>(encrypted)
        {
            new() { Id = 70, VariableSetId = 7, Name = "LegacyV1", IsSensitive = true, Value = ConstructV1Envelope("v1-secret", 7, GetTestMasterKey()) },
            new() { Id = 75, VariableSetId = 7, Name = "LegacyV2", IsSensitive = true, Value = v2Ciphertext },
            new() { Id = 80, VariableSetId = 7, Name = "LegacyPlain", IsSensitive = true, Value = "legacy-plain" }
        };

        var decrypted = await service.DecryptSensitiveVariablesAsync(decryptInput, 7);

        decrypted.Select(v => v.Value).ShouldBe([.. originalValues, "v1-secret", "v2-secret", "legacy-plain"]);
    }

    [Fact]
    public async Task BatchDecrypt_AcrossMultipleVariableSets_UsesEachVariablesOwnSetId()
    {
        var service = MakeService(writeFormat: "V3");
        var set1Vars = await service.EncryptSensitiveVariablesAsync([new Variable { Id = 1, VariableSetId = 10, Name = "A", IsSensitive = true, Value = "secret-a" }], 10);
        var set2Vars = await service.EncryptSensitiveVariablesAsync([new Variable { Id = 2, VariableSetId = 20, Name = "B", IsSensitive = true, Value = "secret-b" }], 20);

        var combined = set1Vars.Concat(set2Vars).ToList();
        var decrypted = await service.DecryptSensitiveVariablesAsync(combined);

        decrypted.Select(v => (v.VariableSetId, v.Value)).ShouldBe([(10, "secret-a"), (20, "secret-b")]);
    }

    [Fact]
    public async Task BatchEncryptAndDecrypt_PreCancelledToken_ThrowsOperationCanceledException()
    {
        var service = MakeService(writeFormat: "V3");
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var variables = new List<Variable>
        {
            new() { Id = 1, VariableSetId = 7, IsSensitive = true, Value = "secret" }
        };

        await Should.ThrowAsync<OperationCanceledException>(() => service.EncryptSensitiveVariablesAsync(variables, 7, cts.Token));
        await Should.ThrowAsync<OperationCanceledException>(() => service.DecryptSensitiveVariablesAsync(variables, 7, cts.Token));
        await Should.ThrowAsync<OperationCanceledException>(() => service.DecryptSensitiveVariablesAsync(variables, cts.Token));
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static VariableEncryptionService MakeService(int? maxBatchParallelism = null, string writeFormat = null)
    {
        var values = new Dictionary<string, string>
        {
            ["Security:VariableEncryption:MasterKey"] = Convert.ToBase64String(GetTestMasterKey())
        };
        if (maxBatchParallelism.HasValue)
            values["Security:VariableEncryption:MaxBatchParallelism"] = maxBatchParallelism.Value.ToString();
        if (writeFormat != null)
            values["Security:VariableEncryption:WriteFormat"] = writeFormat;

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new VariableEncryptionService(new SecuritySetting(configuration));
    }

    private static VariableEncryptionService MakeKeyRingService(int activeKeyId, string writeFormat, Dictionary<int, byte[]> keys)
    {
        var values = new Dictionary<string, string>
        {
            ["Security:VariableEncryption:ActiveKeyId"] = activeKeyId.ToString(),
            ["Security:VariableEncryption:WriteFormat"] = writeFormat
        };
        foreach (var (id, material) in keys)
            values[$"Security:VariableEncryption:Keys:{id}"] = Convert.ToBase64String(material);

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        return new VariableEncryptionService(new SecuritySetting(configuration));
    }

    internal static byte[] GetTestMasterKey(byte seed = 1)
    {
        var key = new byte[32];
        for (var i = 0; i < key.Length; i++) key[i] = (byte)(i + seed);
        return key;
    }

    internal static string ConstructV1Envelope(string plaintext, int variableSetId, byte[] masterKey)
    {
        var salt = BitConverter.GetBytes(variableSetId);
        Array.Resize(ref salt, 16);
        using var pbkdf2 = new Rfc2898DeriveBytes(masterKey, salt, 10000, HashAlgorithmName.SHA256);
        var key = pbkdf2.GetBytes(32);

        var nonce = RandomNumberGenerator.GetBytes(12);
        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var ciphertext = new byte[plainBytes.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plainBytes, ciphertext, tag);

        var envelope = new byte[12 + 16 + ciphertext.Length];
        Buffer.BlockCopy(nonce, 0, envelope, 0, 12);
        Buffer.BlockCopy(tag, 0, envelope, 12, 16);
        Buffer.BlockCopy(ciphertext, 0, envelope, 28, ciphertext.Length);

        return $"SQUID_ENCRYPTED:{Convert.ToBase64String(envelope)}";
    }
}
