using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Configuration;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Shouldly;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Security;
using Squid.Core.Settings.Security;
using Xunit;
using Xunit.Abstractions;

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
    private readonly ITestOutputHelper _output;

    public VariableEncryptionServiceB10Tests(ITestOutputHelper output) => _output = output;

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
    public async Task EncryptThenDecrypt_V2_RoundtripsExactly(string plaintext)
    {
        var service = MakeService();

        var encrypted = service.EncryptAsync(plaintext, variableSetId: 42);

        if (string.IsNullOrEmpty(plaintext))
        {
            // Service short-circuits on empty input — returns plaintext unchanged.
            encrypted.ShouldBe(plaintext);
            return;
        }

        encrypted.ShouldStartWith(VariableEncryptionService.EncryptionPrefixV2,
            customMessage: " encrypts MUST emit V2; legacy V1 prefix is read-only.");

        var decrypted = await service.DecryptAsync(encrypted, variableSetId: 42);

        decrypted.ShouldBe(plaintext);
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

    [Theory]
    [InlineData("simple-secret")]
    [InlineData("unicode: 你好 🔐 deployment")]
    [InlineData("multi-line\nsecret\nwith\nnewlines")]
    public async Task EncryptVariableValueThenDecrypt_V3_RoundtripsExactly(string plaintext)
    {
        var service = MakeService();

        var encrypted = service.EncryptVariableValue(plaintext, variableSetId: 42, variableId: 101);

        encrypted.ShouldStartWith(VariableEncryptionService.EncryptionPrefixV3);
        service.DecryptVariableValue(encrypted, variableSetId: 42, variableId: 101).ShouldBe(plaintext);
        service.IsValidEncryptedValue(encrypted).ShouldBeFalse(
            "the generic at-rest envelope detector remains limited to the unchanged V1/V2 API");
        (await service.DecryptAsync(encrypted, variableSetId: 42)).ShouldBe(encrypted,
            "generic callers do not reinterpret Variable-only V3 values");
    }

    [Fact]
    public void VariableV3_UsesNonceTagCiphertextLayoutAndAuthenticatesVariableSetId()
    {
        var service = MakeService();
        const string plaintext = "layout-pin-test";
        var encrypted = service.EncryptVariableValue(plaintext, variableSetId: 42, variableId: 101);
        var envelope = ReadV3Envelope(encrypted);

        envelope.Length.ShouldBe(9 + 1 + 16 + 12 + 16 + System.Text.Encoding.UTF8.GetByteCount(plaintext));
        Should.Throw<InvalidOperationException>(() => service.DecryptVariableValue(encrypted, variableSetId: 43, variableId: 101));
    }

    [Fact]
    public void VariableV3_AuthenticatesVariableId_AndRejectsSwappedCiphertexts()
    {
        var service = MakeService();
        var first = service.EncryptVariableValue("first", variableSetId: 42, variableId: 101);
        var second = service.EncryptVariableValue("second", variableSetId: 42, variableId: 102);

        service.DecryptVariableValue(first, variableSetId: 42, variableId: 101).ShouldBe("first");
        service.DecryptVariableValue(second, variableSetId: 42, variableId: 102).ShouldBe("second");
        Should.Throw<InvalidOperationException>(() => service.DecryptVariableValue(first, 42, 102));
        Should.Throw<InvalidOperationException>(() => service.DecryptVariableValue(second, 42, 101));
    }

    [Fact]
    public void VariableV3_DefaultWriteControlIsOff_AndLeavesGenericV2WriteUnchanged()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Security:VariableEncryption:MasterKey"] = Convert.ToBase64String(GetTestMasterKey())
            })
            .Build();
        using var service = new VariableEncryptionService(new SecuritySetting(configuration));

        service.V3WritesEnabled.ShouldBeFalse();
        service.EncryptVariableValue("secret", variableSetId: 42).ShouldStartWith(VariableEncryptionService.EncryptionPrefixV2);
        service.EncryptAsync("generic", variableSetId: 42).ShouldStartWith(VariableEncryptionService.EncryptionPrefixV2);
    }

    [Fact]
    public void VariableV3_RequiresStableVariableIdWhenWritesAreEnabled()
    {
        var service = MakeService();

        Should.Throw<InvalidOperationException>(() => service.EncryptVariableValue("secret", variableSetId: 42));
    }

    [Fact]
    public void VariableV3_TamperedNonceTagOrCiphertext_IsRejected()
    {
        var service = MakeService();
        var envelope = ReadV3Envelope(service.EncryptVariableValue("tamper-detection-payload", variableSetId: 8, variableId: 9));

        foreach (var position in new[] { 0, 9, 26, 38, 54 })
        {
            var tampered = envelope.ToArray();
            tampered[position] ^= 0x40;
            var corrupted = $"{VariableEncryptionService.EncryptionPrefixV3}{Convert.ToBase64String(tampered)}";

            Should.Throw<InvalidOperationException>(() => service.DecryptVariableValue(corrupted, variableSetId: 8, variableId: 9));
        }
    }

    [Fact]
    public void VariableV3_DamagedDeletedOrUnsupportedFormatMarker_IsRejected()
    {
        var service = MakeService();
        const int setId = 8;
        const int variableId = 9;
        var encrypted = service.EncryptVariableValue("marked-secret", setId, variableId);

        Should.Throw<InvalidOperationException>(() => service.DecryptVariableValue(
            encrypted[VariableEncryptionService.EncryptionPrefixV3.Length..], setId, variableId));
        Should.Throw<InvalidOperationException>(() => service.DecryptVariableValue(
            encrypted.Replace("SQUID_ENCRYPTED_V3:", "SQUID_ENCRYPTED_V9:", StringComparison.Ordinal), setId, variableId));
        Should.Throw<InvalidOperationException>(() => service.DecryptVariableValue(
            encrypted.Replace("SQUID_ENCRYPTED_V3:", "XQUID_ENCRYPTED_V3:", StringComparison.Ordinal), setId, variableId));
        Should.Throw<InvalidOperationException>(() => service.DecryptVariableValue(
            encrypted.Replace("SQUID_ENCRYPTED_V3:", "BROKEN:", StringComparison.Ordinal), setId, variableId));

        var envelope = ReadV3Envelope(encrypted);
        var damagedMarker = envelope.ToArray();
        damagedMarker[5] ^= 0x40;
        Should.Throw<InvalidOperationException>(() => service.DecryptVariableValue(
            $"{VariableEncryptionService.EncryptionPrefixV3}{Convert.ToBase64String(damagedMarker)}", setId, variableId));

        envelope[9] = 99;
        var unsupportedVersion = $"{VariableEncryptionService.EncryptionPrefixV3}{Convert.ToBase64String(envelope)}";
        Should.Throw<InvalidOperationException>(() => service.DecryptVariableValue(unsupportedVersion, setId, variableId));
    }

    [Fact]
    public void VariableV3_ConcurrentEncryptions_UseDistinctNoncesAndCiphertexts()
    {
        var service = MakeService();
        var encrypted = new System.Collections.Concurrent.ConcurrentBag<(int VariableId, string Value)>();

        Parallel.For(0, 256, index => encrypted.Add((index + 1, service.EncryptVariableValue("same-secret", variableSetId: 7, variableId: index + 1))));

        var values = encrypted.ToArray();
        values.Select(value => value.Value).Distinct(StringComparer.Ordinal).Count().ShouldBe(values.Length);
        values.Select(value => Convert.ToHexString(ReadV3Envelope(value.Value).AsSpan(26, 12).ToArray()))
            .Distinct(StringComparer.Ordinal).Count().ShouldBe(values.Length);
        values.ShouldAllBe(value => service.DecryptVariableValue(value.Value, 7, value.VariableId) == "same-secret");
    }

    [Fact]
    public void VariableV3_SameKeySurvivesServiceRestart_AndRotationReadsUsingRetiredKey()
    {
        var masterKey = GetTestMasterKey();
        var firstService = MakeService(masterKey);
        var encrypted = firstService.EncryptVariableValue("persists-across-restart", variableSetId: 17, variableId: 23);

        var restartedService = MakeService(masterKey.ToArray());
        restartedService.DecryptVariableValue(encrypted, variableSetId: 17, variableId: 23).ShouldBe("persists-across-restart");

        var rotatedKey = masterKey.ToArray();
        rotatedKey[0] ^= 0x80;
        var rotatedService = MakeService(rotatedKey, masterKey);
        rotatedService.DecryptVariableValue(rotatedService.EncryptVariableValue("new-key", 17, 24), 17, 24).ShouldBe("new-key");
        rotatedService.DecryptVariableValue(encrypted, variableSetId: 17, variableId: 23).ShouldBe("persists-across-restart");

        var legacyV2 = MakeService(masterKey).EncryptAsync("legacy-before-rotation", 17);
        rotatedService.DecryptVariableValue(legacyV2, variableSetId: 17).ShouldBe("legacy-before-rotation");
        var legacyV1 = ConstructV1Envelope("legacy-v1-before-rotation", 17, masterKey);
        rotatedService.DecryptVariableValue(legacyV1, variableSetId: 17).ShouldBe("legacy-v1-before-rotation");
        rotatedService.Decrypt(legacyV2, 17).ShouldBe("legacy-before-rotation",
            "generic V1/V2 decrypt uses configured retired keys without changing its envelope format");
        rotatedService.Decrypt(legacyV1, 17).ShouldBe("legacy-v1-before-rotation");
    }

    [Fact]
    public void VariableV3_NewScopeUsesReloadedMasterKey_AndExistingScopeKeepsItsKeySnapshot()
    {
        var oldKey = GetTestMasterKey();
        var newKey = oldKey.ToArray();
        newKey[0] ^= 0x80;
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Security:VariableEncryption:MasterKey"] = Convert.ToBase64String(oldKey),
                ["Security:VariableEncryption:EnableV3Writes"] = "true"
            })
            .Build();
        var setting = new SecuritySetting(configuration);
        using var oldScope = new VariableEncryptionService(setting);
        var oldCiphertext = oldScope.EncryptVariableValue("old-scope", 17, 23);

        configuration["Security:VariableEncryption:MasterKey"] = Convert.ToBase64String(newKey);
        configuration["Security:VariableEncryption:PreviousMasterKeys:0"] = Convert.ToBase64String(oldKey);

        // A scope snapshots the configuration; the next scope observes a reloaded key ring.
        oldScope.DecryptVariableValue(oldCiphertext, 17, 23).ShouldBe("old-scope");
        using var newScope = new VariableEncryptionService(setting);
        newScope.DecryptVariableValue(oldCiphertext, 17, 23).ShouldBe("old-scope");
        var newCiphertext = newScope.EncryptVariableValue("new-scope", 17, 23);
        Should.Throw<InvalidOperationException>(() => oldScope.DecryptVariableValue(newCiphertext, 17, 23));
    }

    [Fact]
    public async Task EncryptBatch_ThirtySensitiveValues_EmitsV3WithoutPerValuePbkdf2()
    {
        using var service = MakeService();
        var variables = Enumerable.Range(0, 30)
            .Select(id => new Variable { Id = id + 1, IsSensitive = true, Value = $"secret-{id}" })
            .ToList();

        var encrypted = await service.EncryptSensitiveVariablesAsync(variables, 7);

        encrypted.ShouldAllBe(variable => variable.Value.StartsWith(VariableEncryptionService.EncryptionPrefixV3, StringComparison.Ordinal));
        encrypted.Select(variable => service.DecryptVariableValue(variable.Value, 7, variable.Id))
            .ShouldBe(variables.Select(variable => variable.Value));
    }

    [Fact]
    public async Task Performance_ThirtySensitiveValues_ComparePreviousPbkdf2PathWithCachedKeyPath()
    {
        using var service = MakeService();
        const int variableCount = 30;
        var previousPathTimer = Stopwatch.StartNew();
        await Parallel.ForEachAsync(
            Enumerable.Range(0, variableCount),
            new ParallelOptions { MaxDegreeOfParallelism = 4 },
            (index, cancellationToken) =>
            {
                service.EncryptAsync($"secret-{index}", 7);
                return ValueTask.CompletedTask;
            });
        previousPathTimer.Stop();

        var variables = Enumerable.Range(0, variableCount)
            .Select(index => new Variable { Id = index + 1, IsSensitive = true, Value = $"secret-{index}" })
            .ToList();
        var cachedPathTimer = Stopwatch.StartNew();
        await service.EncryptSensitiveVariablesAsync(variables, 7);
        cachedPathTimer.Stop();

        _output.WriteLine("30 values: previous V2 PBKDF2 path (parallelism 4)={0:F1} ms; cached V3 batch={1:F1} ms; PBKDF2 writes: 30 -> 0.",
            previousPathTimer.Elapsed.TotalMilliseconds, cachedPathTimer.Elapsed.TotalMilliseconds);
    }

    [Fact]
    public void VariableV3_WeakMasterKey_FailsClosedEvenWhenGenericEnforcementIsOff()
    {
        var envVar = VariableEncryptionService.EnforcementEnvVar;
        var previous = System.Environment.GetEnvironmentVariable(envVar);
        System.Environment.SetEnvironmentVariable(envVar, "off");
        try
        {
            var service = MakeService(Array.Empty<byte>());

            Should.Throw<InvalidOperationException>(() => service.EncryptVariableValue("secret", variableSetId: 7, variableId: 1));
            Should.Throw<InvalidOperationException>(() => service.DecryptVariableValue(
                $"{VariableEncryptionService.EncryptionPrefixV3}{Convert.ToBase64String(new byte[44])}", 7));
        }
        finally
        {
            System.Environment.SetEnvironmentVariable(envVar, previous);
        }
    }

    [Fact]
    public void VariableV3_InvalidRetiredMasterKey_FailsServiceConstruction()
    {
        Should.Throw<InvalidOperationException>(() => MakeService(GetTestMasterKey(), [1, 2, 3]));
    }

    [Fact]
    public void VariableV3_DisposeClearsTheScopedKeyCacheAndRejectsFurtherUse()
    {
        var service = MakeService();
        service.EncryptVariableValue("secret", 7, 1).ShouldStartWith(VariableEncryptionService.EncryptionPrefixV3);

        service.Dispose();

        Should.Throw<InvalidOperationException>(() => service.EncryptVariableValue("secret", 7, 1));
        Should.Throw<InvalidOperationException>(() => service.DecryptVariableValue(
            $"{VariableEncryptionService.EncryptionPrefixV3}{Convert.ToBase64String(new byte[44])}", 7));
    }

    [Fact]
    public async Task VariableDecrypt_ReadsHistoricalV1AndV2Envelopes()
    {
        var service = MakeService();
        const int variableSetId = 100;
        var v1 = ConstructV1Envelope("legacy-v1", variableSetId, GetTestMasterKey());
        var v2 = service.EncryptAsync("legacy-v2", variableSetId);

        service.DecryptVariableValue(v1, variableSetId).ShouldBe("legacy-v1");
        (await service.DecryptVariableValueAsync(v2, variableSetId)).ShouldBe("legacy-v2");
    }

    [Fact]
    public void VariableDecrypt_ReadsHistoricalUnboundV3Envelope()
    {
        var service = MakeService();
        const int variableSetId = 100;
        var legacyV3 = ConstructLegacyV3Envelope("legacy-v3", variableSetId, GetTestMasterKey());

        service.DecryptVariableValue(legacyV3, variableSetId).ShouldBe("legacy-v3");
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
    public void IsValidEncryptedValue_RecognisesBothV1AndV2()
    {
        var service = MakeService();

        var v2 = service.EncryptAsync("test", variableSetId: 1);
        var v1 = ConstructV1Envelope("test", variableSetId: 1, masterKey: GetTestMasterKey());

        service.IsValidEncryptedValue(v2).ShouldBeTrue();
        service.IsValidEncryptedValue(v1).ShouldBeTrue();
        service.IsValidEncryptedValue("plaintext-not-encrypted").ShouldBeFalse();
        service.IsValidEncryptedValue("").ShouldBeFalse();
        service.IsValidEncryptedValue(null).ShouldBeFalse();
    }

    [Fact]
    public void V2EnvelopeLayout_PrefixSaltNonceTagCiphertext()
    {
        // Pin the byte layout — any future shape change (e.g. moving salt
        // after nonce) would break dual-format decrypt and break in-flight
        // ciphertexts. Layout: V2_prefix || base64(salt(16) || nonce(12)
        // || tag(16) || ciphertext(var)).
        var service = MakeService();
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
    public async Task EncryptBatch_MixedValues_PreservesOrderAndUsesIndependentNonces()
    {
        var service = MakeService();
        var variables = new List<Variable>
        {
            new() { Id = 10, IsSensitive = true, Value = "first secret" },
            new() { Id = 20, Value = "public" },
            new() { Id = 30, IsSensitive = true, Value = "" },
            new() { Id = 40, IsSensitive = true, Value = "second secret" },
            new() { Id = 50, IsSensitive = true }
        };
        var originalValues = variables.Select(variable => variable.Value).ToArray();

        var encrypted = await service.EncryptSensitiveVariablesAsync(variables, 7);

        encrypted.Select(variable => variable.Id).ShouldBe(variables.Select(variable => variable.Id));
        variables.Select(variable => variable.Value).ShouldBe(originalValues);
        encrypted[1].Value.ShouldBe("public");
        encrypted[2].Value.ShouldBe("");
        encrypted[4].Value.ShouldBeNull();

        var first = ReadV3Envelope(encrypted[0].Value);
        var second = ReadV3Envelope(encrypted[3].Value);
        first.AsSpan(26, 12).SequenceEqual(second.AsSpan(26, 12)).ShouldBeFalse();

        var decrypted = await service.DecryptSensitiveVariablesAsync(encrypted, 7);
        decrypted.Select(variable => variable.Value).ShouldBe(originalValues);
    }

    [Fact]
    public async Task EncryptBatch_CancelledDuringEncryption_CanRetry()
    {
        var service = MakeService();
        using var cancellation = new CancellationTokenSource();
        var variables = Enumerable.Range(1, 5)
            .Select(id => new Variable { Id = id, IsSensitive = true, Value = "secret" }).ToList();

        var previousLogger = Log.Logger;
        using var logger = new LoggerConfiguration().MinimumLevel.Debug()
            .WriteTo.Sink(new CancelOnEncryption(cancellation)).CreateLogger();
        Log.Logger = logger;
        try
        {
            var exception = await Should.ThrowAsync<OperationCanceledException>(
                () => service.EncryptSensitiveVariablesAsync(variables, 7, cancellation.Token));
            exception.CancellationToken.ShouldBe(cancellation.Token);
        }
        finally
        {
            Log.Logger = previousLogger;
        }

        using var retryTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var encrypted = await service.EncryptSensitiveVariablesAsync(variables, 7, retryTimeout.Token);
        encrypted.Count.ShouldBe(variables.Count);
        variables.ShouldAllBe(variable => variable.Value == "secret");
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private static byte[] ReadV3Envelope(string ciphertext)
    {
        ciphertext.ShouldStartWith(VariableEncryptionService.EncryptionPrefixV3);
        return Convert.FromBase64String(ciphertext[VariableEncryptionService.EncryptionPrefixV3.Length..]);
    }

    private sealed class CancelOnEncryption(CancellationTokenSource cancellation) : ILogEventSink
    {
        public void Emit(LogEvent logEvent)
        {
            if (logEvent.MessageTemplate.Text.StartsWith("Successfully encrypted variable", StringComparison.Ordinal))
                cancellation.Cancel();
        }
    }

    private static VariableEncryptionService MakeService(byte[] masterKey = null, params byte[][] previousMasterKeys)
    {
        var key = masterKey ?? GetTestMasterKey();
        var values = new Dictionary<string, string>
        {
            ["Security:VariableEncryption:MasterKey"] = Convert.ToBase64String(key),
            ["Security:VariableEncryption:EnableV3Writes"] = "true"
        };
        for (var index = 0; index < previousMasterKeys.Length; index++)
            values[$"Security:VariableEncryption:PreviousMasterKeys:{index}"] = Convert.ToBase64String(previousMasterKeys[index]);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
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

    private static string ConstructLegacyV3Envelope(string plaintext, int variableSetId, byte[] masterKey)
    {
        var keyId = System.Security.Cryptography.SHA256.HashData(masterKey)[..16];
        var key = HKDF.DeriveKey(
            HashAlgorithmName.SHA256,
            masterKey,
            32,
            salt: null,
            info: Encoding.UTF8.GetBytes("Squid.VariableEncryption.VariableValue.AES-256-GCM.v3"));
        var nonce = RandomNumberGenerator.GetBytes(12);
        var plainBytes = Encoding.UTF8.GetBytes(plaintext);
        var ciphertext = new byte[plainBytes.Length];
        var tag = new byte[16];
        var aadPrefix = Encoding.UTF8.GetBytes("Squid.VariableEncryption.VariableValue.v3\0");
        var aad = new byte[aadPrefix.Length + keyId.Length + sizeof(int)];
        Buffer.BlockCopy(aadPrefix, 0, aad, 0, aadPrefix.Length);
        Buffer.BlockCopy(keyId, 0, aad, aadPrefix.Length, keyId.Length);
        System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(aad.AsSpan(aadPrefix.Length + keyId.Length), variableSetId);
        using (var aes = new AesGcm(key, 16)) aes.Encrypt(nonce, plainBytes, ciphertext, tag, aad);

        var envelope = new byte[keyId.Length + nonce.Length + tag.Length + ciphertext.Length];
        Buffer.BlockCopy(keyId, 0, envelope, 0, keyId.Length);
        Buffer.BlockCopy(nonce, 0, envelope, keyId.Length, nonce.Length);
        Buffer.BlockCopy(tag, 0, envelope, keyId.Length + nonce.Length, tag.Length);
        Buffer.BlockCopy(ciphertext, 0, envelope, keyId.Length + nonce.Length + tag.Length, ciphertext.Length);
        CryptographicOperations.ZeroMemory(key);
        return $"{VariableEncryptionService.EncryptionPrefixV3}{Convert.ToBase64String(envelope)}";
    }
}
