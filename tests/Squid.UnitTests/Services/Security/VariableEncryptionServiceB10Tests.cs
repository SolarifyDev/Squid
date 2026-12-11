using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;
using Shouldly;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Security;
using Squid.Core.Settings.Security;
using Xunit;

namespace Squid.UnitTests.Services.Security;

/// <summary>
/// P1-B.10: pin the V2 envelope upgrade for variable encryption.
///
/// <para><b>The bug it closes</b>: pre-fix <c>DeriveKey</c> used a
/// DETERMINISTIC salt (variableSetId padded with zeros) and only
/// <c>10_000</c> PBKDF2 iterations — well below the OWASP 2023
/// recommendation of 600k. Two consequences:</para>
/// <list type="bullet">
///   <item>Same salt across all variables in a set → if an attacker
///         recovers the derived key for ONE variable they recover ALL
///         of them.</item>
///   <item>10k iters is brute-force-feasible on modern hardware; OWASP
///         600k is the modern floor.</item>
/// </list>
///
/// <para><b>Fix</b>: V2 envelope with prefix <c>SQUID_ENCRYPTED_V2:</c>,
/// random per-payload 16-byte salt embedded in the envelope, and 600k
/// PBKDF2-SHA256 iters. Existing V1 ciphertexts (<c>SQUID_ENCRYPTED:</c>
/// prefix) remain readable via the dual-format decrypt path — no DB
/// migration needed; ciphertexts upgrade naturally as variables are
/// rewritten.</para>
/// </summary>
// Serialised with the other VariableEncryptionService tests: those mutate the
// process-global SQUID_MASTER_KEY_ENFORCEMENT env var (read by the ctor via
// ReadEnforcementMode), so any class that CONSTRUCTS the service must not run in
// parallel with them — else a future empty/weak-key construction here could read a
// transiently-set mode and flake.
[Collection(Squid.UnitTests.Support.GlobalStateSerialisedCollection.Name)]
public sealed class VariableEncryptionServiceB10Tests
{
    [Fact]
    public void EncryptionPrefixV2_PinnedLiteral()
    {
        // Operators may grep ciphertexts in DB dumps to identify
        // pre/post-V2 entries. Pin the literal.
        VariableEncryptionService.EncryptionPrefixV2.ShouldBe("SQUID_ENCRYPTED_V2:");
    }

    [Fact]
    public void EncryptionPrefixV3_PinnedLiteral()
    {
        VariableEncryptionService.EncryptionPrefixV3.ShouldBe("SQUID_ENCRYPTED_V3:");
    }

    [Fact]
    public void Pbkdf2IterationsV2_AtOrAboveOwasp2023Floor()
    {
        VariableEncryptionService.Pbkdf2IterationsV2.ShouldBeGreaterThanOrEqualTo(600_000,
            customMessage: "OWASP 2023 PBKDF2-SHA256 recommendation; lowering past this requires explicit re-evaluation.");
    }

    [Fact]
    public void SaltSizeBytesV2_Is16Bytes()
    {
        VariableEncryptionService.SaltSizeBytesV2.ShouldBe(16);
    }

    [Theory]
    [InlineData("simple-secret")]
    [InlineData("")]   // empty roundtrip should also be safe
    [InlineData("multi-line\nsecret\nwith\nnewlines")]
    [InlineData("unicode: 你好 🔐 deployment")]
    [InlineData("80-char-payload-hits-multiple-aes-blocks-0123456789ABCDEF0123456789ABCDEF")]
    public async Task EncryptThenDecrypt_V3Default_RoundtripsExactly(string plaintext)
    {
        var service = MakeService();

        var encrypted = service.EncryptAsync(plaintext, variableSetId: 42);

        if (string.IsNullOrEmpty(plaintext))
        {
            encrypted.ShouldBe(plaintext);
            return;
        }

        encrypted.ShouldStartWith(VariableEncryptionService.EncryptionPrefixV3,
            customMessage: "default encrypts emit V3 (per-payload random salt + HKDF-SHA256).");

        var decrypted = await service.DecryptAsync(encrypted, variableSetId: 42);

        decrypted.ShouldBe(plaintext);
    }

    [Theory]
    [InlineData("simple-secret")]
    [InlineData("")]   // empty roundtrip should also be safe
    [InlineData("unicode: 你好 🔐 deployment")]
    public async Task EncryptThenDecrypt_V2WriteFormatOptOut_RoundtripsExactly(string plaintext)
    {
        var service = MakeService(writeFormat: "V2");

        var encrypted = service.EncryptAsync(plaintext, variableSetId: 42);

        if (string.IsNullOrEmpty(plaintext))
        {
            // Service short-circuits on empty input — returns plaintext unchanged.
            encrypted.ShouldBe(plaintext);
            return;
        }

        encrypted.ShouldStartWith(VariableEncryptionService.EncryptionPrefixV2,
            customMessage: "WriteFormat=V2 must emit V2 for stage-1 rolling upgrades.");

        var decrypted = await MakeService().DecryptAsync(encrypted, variableSetId: 42);

        decrypted.ShouldBe(plaintext);
    }

    [Fact]
    public void WriteFormat_UnsupportedValue_FailsFastAtConstruction()
    {
        Should.Throw<InvalidOperationException>(() => MakeService(writeFormat: "V99"));
    }

    [Fact]
    public void V3EnvelopeLayout_PrefixVersionSaltNonceTagCiphertext_AndAuthenticatesScope()
    {
        var service = MakeService();
        const string plaintext = "v3-layout-pin-test";

        var encrypted = service.EncryptAsync(plaintext, variableSetId: 42);
        var envelope = Convert.FromBase64String(encrypted[VariableEncryptionService.EncryptionPrefixV3.Length..]);

        // version(1) + salt(16) + nonce(12) + tag(16) + ciphertext(var)
        var expectedLength = 1 + 16 + 12 + 16 + System.Text.Encoding.UTF8.GetByteCount(plaintext);
        envelope.Length.ShouldBe(expectedLength);
        envelope[0].ShouldBe(VariableEncryptionService.EnvelopeVersionV3);

        // Moving ciphertext across variableSetId / scopeId must fail GCM authentication.
        Should.Throw<InvalidOperationException>(() => service.Decrypt(encrypted, variableSetId: 43));

        // Tampering any byte (version, salt, nonce, tag, ciphertext) must fail.
        foreach (var position in new[] { 0, 1, 17, 29, 45 })
        {
            var tampered = envelope.ToArray();
            tampered[position] ^= 0x40;
            var corrupted = $"{VariableEncryptionService.EncryptionPrefixV3}{Convert.ToBase64String(tampered)}";

            Should.Throw<InvalidOperationException>(() => service.Decrypt(corrupted, variableSetId: 42));
        }

        // Truncated envelope must fail.
        var truncated = $"{VariableEncryptionService.EncryptionPrefixV3}{Convert.ToBase64String(envelope[..44])}";
        Should.Throw<InvalidOperationException>(() => service.Decrypt(truncated, variableSetId: 42));
    }

    [Fact]
    public async Task V3_WarnOrOffEmptyMasterKey_RemainsNonBreaking()
    {
        var envVar = VariableEncryptionService.EnforcementEnvVar;
        var prior = System.Environment.GetEnvironmentVariable(envVar);
        System.Environment.SetEnvironmentVariable(envVar, "off");
        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["Security:VariableEncryption:MasterKey"] = string.Empty
                })
                .Build();
            var service = new VariableEncryptionService(new SecuritySetting(configuration));

            var encrypted = service.EncryptAsync("dev-secret", variableSetId: 7);
            encrypted.ShouldStartWith(VariableEncryptionService.EncryptionPrefixV3);
            (await service.DecryptAsync(encrypted, variableSetId: 7)).ShouldBe("dev-secret");
        }
        finally
        {
            System.Environment.SetEnvironmentVariable(envVar, prior);
        }
    }

    [Fact]
    public void EncryptTwice_SamePlaintext_ProducesDifferentCiphertexts()
    {
        // Random per-payload salt + random nonce → identical plaintext
        // produces DIFFERENT envelope bytes each call. Critical for the
        // "attacker can detect repeated values in DB" attack.
        var service = MakeService();

        var c1 = service.EncryptAsync("same-secret", variableSetId: 7);
        var c2 = service.EncryptAsync("same-secret", variableSetId: 7);

        c1.ShouldNotBe(c2,
            customMessage:
                "Two encrypts of the same plaintext must NEVER produce the same ciphertext. " +
                "Pre-fix V1 used deterministic salt — same plaintext + same VariableSetId → " +
                "identical bytes. Post-fix V2 uses random per-payload salt + random nonce.");
    }

    [Fact]
    public async Task DecryptV1Ciphertext_PostPhase8Service_StillReadable()
    {
        // Backward compat: a ciphertext written by a server
        // (V1 prefix `SQUID_ENCRYPTED:`) MUST decrypt cleanly post-upgrade.
        // Otherwise every existing sensitive variable in production would
        // become unreadable on deploy.
        //
        // We construct a V1 envelope by hand using the same KDF / cipher
        // params the pre-fix code used. If post-fix DecryptAsync still
        // returns the original plaintext, the dual-format path works.
        var service = MakeService();

        var v1Envelope = ConstructV1Envelope("legacy-payload", variableSetId: 100, masterKey: GetTestMasterKey());

        var decrypted = await service.DecryptAsync(v1Envelope, variableSetId: 100);

        decrypted.ShouldBe("legacy-payload",
            customMessage: "V1 ciphertexts in DB MUST remain readable post-upgrade.");
    }

    [Fact]
    public void IsValidEncryptedValue_RecognisesV1V2AndV3_AndIsModernEnvelopeExcludesV1()
    {
        var v3Service = MakeService();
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

    [Fact]
    public void V2EnvelopeLayout_PrefixSaltNonceTagCiphertext()
    {
        // Pin the V2 byte layout — any future shape change (e.g. moving salt
        // after nonce) would break dual-format decrypt and break in-flight
        // ciphertexts. Layout: V2_prefix || base64(salt(16) || nonce(12)
        // || tag(16) || ciphertext(var)).
        var service = MakeService(writeFormat: "V2");
        const string plaintext = "layout-pin-test";

        var encrypted = service.EncryptAsync(plaintext, variableSetId: 1);
        var base64Body = encrypted.Substring(VariableEncryptionService.EncryptionPrefixV2.Length);
        var envelope = Convert.FromBase64String(base64Body);

        // Salt(16) + Nonce(12) + Tag(16) + Ciphertext(plaintext.Length, since AES-GCM doesn't pad)
        var expectedLength = 16 + 12 + 16 + System.Text.Encoding.UTF8.GetByteCount(plaintext);
        envelope.Length.ShouldBe(expectedLength,
            customMessage: $"Envelope must be exactly salt(16) + nonce(12) + tag(16) + ciphertext({System.Text.Encoding.UTF8.GetByteCount(plaintext)}) = {expectedLength}.");
    }

    [Fact]
    public async Task BatchEncryptAndDecrypt_HundredSensitiveValues_V3RoundTripsWithIndependentEnvelopes()
    {
        var service = MakeService();
        var variables = Enumerable.Range(0, 100)
            .Select(i => new Variable { Id = i + 1, VariableSetId = 7, Name = $"Secret.{i}", IsSensitive = true, Value = "identical-secret" })
            .ToList();

        var encrypted = await service.EncryptSensitiveVariablesAsync(variables, 7);

        encrypted.ShouldAllBe(v => v.Value.StartsWith(VariableEncryptionService.EncryptionPrefixV3, StringComparison.Ordinal));
        encrypted.Select(v => v.Value).Distinct(StringComparer.Ordinal).Count().ShouldBe(100);

        var decrypted = await service.DecryptSensitiveVariablesAsync(encrypted, 7);
        decrypted.Select(v => v.Value).ShouldBe(variables.Select(v => v.Value));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(1)]
    [InlineData(4)]
    public async Task BatchEncryptAndDecrypt_MixedVariables_PreservesOrderMetadataAndRoundTrips(int? maxBatchParallelism)
    {
        var service = MakeService(maxBatchParallelism);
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
        variables.Select(v => v.Value).ShouldBe(originalValues, customMessage: "batch encrypt must not mutate caller inputs");
        encrypted[0].CreatedDate.ShouldBe(created);
        encrypted[0].CreatedBy.ShouldBe(5);
        encrypted[0].Value.ShouldStartWith(VariableEncryptionService.EncryptionPrefixV3);
        encrypted[1].Value.ShouldBe("public-value");
        encrypted[2].Value.ShouldBe("");
        encrypted[3].Value.ShouldStartWith(VariableEncryptionService.EncryptionPrefixV3);
        encrypted[3].Value.ShouldNotBe(encrypted[0].Value, customMessage: "parallel encrypts must use independent random salts and nonces");
        encrypted[4].Value.ShouldBeNull();
        encrypted[5].Value.ShouldStartWith(VariableEncryptionService.EncryptionPrefixV3);

        // Also include legacy V1, legacy V2, and legacy plaintext in the same decrypt batch.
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
    public async Task BatchEncryptAndDecrypt_PreCancelledToken_ThrowsOperationCanceledException()
    {
        var service = MakeService();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var variables = new List<Variable>
        {
            new() { Id = 1, IsSensitive = true, Value = "secret" }
        };

        await Should.ThrowAsync<OperationCanceledException>(() => service.EncryptSensitiveVariablesAsync(variables, 7, cts.Token));
        await Should.ThrowAsync<OperationCanceledException>(() => service.DecryptSensitiveVariablesAsync(variables, 7, cts.Token));
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static VariableEncryptionService MakeService(int? maxBatchParallelism = null, string writeFormat = null)
    {
        var key = GetTestMasterKey();
        var values = new Dictionary<string, string>
        {
            ["Security:VariableEncryption:MasterKey"] = Convert.ToBase64String(key)
        };
        if (maxBatchParallelism.HasValue)
            values["Security:VariableEncryption:MaxBatchParallelism"] = maxBatchParallelism.Value.ToString();
        if (writeFormat != null)
            values["Security:VariableEncryption:WriteFormat"] = writeFormat;

        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
        var setting = new SecuritySetting(configuration);
        return new VariableEncryptionService(setting);
    }

    private static byte[] GetTestMasterKey()
    {
        var key = new byte[32];
        for (var i = 0; i < key.Length; i++) key[i] = (byte)(i + 1);
        return key;
    }

    /// <summary>
    /// Reconstructs a V1 ciphertext using the SAME KDF/cipher parameters
    /// the service used. Lets us prove the dual-format
    /// decrypt path can read pre-upgrade ciphertexts without spinning up
    /// a separate "old-version" service.
    /// </summary>
    private static string ConstructV1Envelope(string plaintext, int variableSetId, byte[] masterKey)
    {
        // V1 KDF: deterministic salt from variableSetId padded to 16 bytes,
        // 10_000 iters, SHA-256, 32-byte output.
        var salt = BitConverter.GetBytes(variableSetId);
        Array.Resize(ref salt, 16);
        using var pbkdf2 = new System.Security.Cryptography.Rfc2898DeriveBytes(
            masterKey, salt, 10000, System.Security.Cryptography.HashAlgorithmName.SHA256);
        var key = pbkdf2.GetBytes(32);

        // V1 cipher: AES-GCM, 12-byte random nonce, 16-byte tag.
        var nonce = System.Security.Cryptography.RandomNumberGenerator.GetBytes(12);
        var plainBytes = System.Text.Encoding.UTF8.GetBytes(plaintext);
        var ciphertext = new byte[plainBytes.Length];
        var tag = new byte[16];
        using var aes = new System.Security.Cryptography.AesGcm(key, 16);
        aes.Encrypt(nonce, plainBytes, ciphertext, tag);

        // V1 layout: nonce(12) || tag(16) || ciphertext(var)  → no salt,
        // no version byte, base64-encoded.
        var envelope = new byte[12 + 16 + ciphertext.Length];
        Buffer.BlockCopy(nonce, 0, envelope, 0, 12);
        Buffer.BlockCopy(tag, 0, envelope, 12, 16);
        Buffer.BlockCopy(ciphertext, 0, envelope, 28, ciphertext.Length);

        return $"SQUID_ENCRYPTED:{Convert.ToBase64String(envelope)}";
    }
}
