using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Tentacle;
using Squid.Message.Hardening;
using Squid.Message.Models.Deployments.Variable;
using CalamariDecryptor = Squid.Calamari.Variables.SensitiveVariableDecryptor;
using CalamariMode = Squid.Calamari.Hardening.EnforcementMode;
using TentacleDecryptor = Squid.Tentacle.ScriptExecution.SensitiveVariableDecryptor;

namespace Squid.UnitTests.Services.DeploymentExecution.Script;

/// <summary>
/// S-08: the sensitive-variable envelope is chosen per receiver — V2 whenever the receiving side is known to read it, V1 otherwise
/// (unknown / old agent: no config change needed), with the existing enforcement mode as the override. These pin the single decision
/// point and prove that every V2 receiver path decrypts with the REAL decryptors (Calamari and the Tentacle masker).
/// </summary>
public sealed class SensitiveVariableFormatPolicyTests
{
    private const string Secret = "S-08-real-decryptor-marker";

    public static IEnumerable<object[]> AgentVersions => new[]
    {
        new object[] { "1.7.0", true }, new object[] { "1.9.12", true }, new object[] { "2.0.0", true }, new object[] { "v1.8.1", true },
        new object[] { "1.7.0-rc.1", true }, new object[] { "1.7.3+build.5", true },
        new object[] { "1.6.9", false }, new object[] { "1.5.0", false }, new object[] { "0.0.0", false },
        new object[] { "", false }, new object[] { null, false }, new object[] { "   ", false }, new object[] { "unknown", false }, new object[] { "dev", false }
    };

    [Theory]
    [MemberData(nameof(AgentVersions))]
    public void Warn_FollowsTheReportedAgentVersion(string version, bool expectV2)
    {
        var format = SensitiveVariableFormatPolicy.Decide(EnforcementMode.Warn, SensitiveVariableReceiver.Agent(version));

        format.ShouldBe(expectV2 ? SensitiveVariableFormat.V2 : SensitiveVariableFormat.V1);
    }

    [Theory]
    [InlineData(EnforcementMode.Warn, SensitiveVariableFormat.V2)]
    [InlineData(EnforcementMode.Strict, SensitiveVariableFormat.V2)]
    [InlineData(EnforcementMode.Off, SensitiveVariableFormat.V1)]
    public void ServerLocal_FollowsTheModeButDefaultsToV2(EnforcementMode mode, SensitiveVariableFormat expected)
    {
        SensitiveVariableFormatPolicy.Decide(mode, SensitiveVariableReceiver.ServerLocal).ShouldBe(expected);
    }

    [Theory]
    [InlineData("1.6.0")]
    [InlineData("")]
    [InlineData(null)]
    public void Strict_ForcesV2_EvenForAnOldOrUnknownAgent(string version)
    {
        SensitiveVariableFormatPolicy.Decide(EnforcementMode.Strict, SensitiveVariableReceiver.Agent(version)).ShouldBe(SensitiveVariableFormat.V2);
    }

    [Theory]
    [InlineData("1.9.12")]
    [InlineData("")]
    public void Off_PinsV1_EvenForANewAgent(string version)
    {
        SensitiveVariableFormatPolicy.Decide(EnforcementMode.Off, SensitiveVariableReceiver.Agent(version)).ShouldBe(SensitiveVariableFormat.V1);
    }

    [Fact]
    public void MinimumVersion_IsPinned()
    {
        SensitiveVariableFormatPolicy.MinimumV2AgentVersion.ShouldBe("1.7.0");
    }

    // ── resolver: reads the real capabilities cache the dispatch selector already trusts ──

    [Theory]
    [InlineData("1.9.12", SensitiveVariableFormat.V2)]
    [InlineData("1.6.9", SensitiveVariableFormat.V1)]
    public void Resolver_ReadsTheAgentVersionFromTheCapabilitiesCache(string version, SensitiveVariableFormat expected)
    {
        var cache = new InMemoryMachineRuntimeCapabilitiesCache();
        cache.Store(7, new Dictionary<string, string>(), version);

        ResolverWith(cache, EnforcementMode.Warn).ForMachine(7).ShouldBe(expected);
    }

    [Fact]
    public void Resolver_ColdCacheAndNoCache_AreV1()
    {
        ResolverWith(new InMemoryMachineRuntimeCapabilitiesCache(), EnforcementMode.Warn).ForMachine(99).ShouldBe(SensitiveVariableFormat.V1);
        ResolverWith(null, EnforcementMode.Warn).ForMachine(99).ShouldBe(SensitiveVariableFormat.V1);
    }

    [Fact]
    public void Resolver_OneMachinesVersionDoesNotLeakToAnother()
    {
        var cache = new InMemoryMachineRuntimeCapabilitiesCache();
        cache.Store(1, new Dictionary<string, string>(), "1.9.12");
        cache.Store(2, new Dictionary<string, string>(), "1.6.0");

        var resolver = ResolverWith(cache, EnforcementMode.Warn);

        resolver.ForMachine(1).ShouldBe(SensitiveVariableFormat.V2);
        resolver.ForMachine(2).ShouldBe(SensitiveVariableFormat.V1);
    }

    [Theory]
    [InlineData(EnforcementMode.Strict, "1.0.0", SensitiveVariableFormat.V2)]
    [InlineData(EnforcementMode.Off, "9.9.9", SensitiveVariableFormat.V1)]
    public void Resolver_EnforcementEnvVarStaysTheOverride(EnforcementMode mode, string version, SensitiveVariableFormat expected)
    {
        var cache = new InMemoryMachineRuntimeCapabilitiesCache();
        cache.Store(3, new Dictionary<string, string>(), version);

        ResolverWith(cache, mode).ForMachine(3).ShouldBe(expected);
    }

    // ── the real decryptors read every V2 receiver path; an old agent still gets V1 ──

    [Theory]
    [InlineData("1.7.0")]
    [InlineData("1.9.12")]
    public void V2Agent_RealCalamariAndRealTentacleMasker_DecryptEvenWhenLegacyIsRefused(string agentVersion)
    {
        var (bytes, password) = Produce(ResolverFor(agentVersion).ForMachine(5));

        Encoding.ASCII.GetString(bytes, 0, 4).ShouldBe("V2__");
        AssertReadByBothDecryptors(bytes, password);
    }

    [Fact]
    public void ServerLocal_RealCalamariAndRealTentacleMasker_Decrypt()
    {
        var (bytes, password) = Produce(ResolverWith(null, EnforcementMode.Warn).ForServerLocal());

        Encoding.ASCII.GetString(bytes, 0, 4).ShouldBe("V2__");
        AssertReadByBothDecryptors(bytes, password);
    }

    [Theory]
    [InlineData("1.6.9")]
    [InlineData("1.5.0")]
    [InlineData(null)]
    public void OldOrUnknownAgent_StillGetsLegacyV1_WhichTheLegacyAcceptingDecryptorsRead(string agentVersion)
    {
        var (bytes, password) = Produce(ResolverFor(agentVersion).ForMachine(5));

        Encoding.ASCII.GetString(bytes, 0, 4).ShouldBe("IV__");
        new CalamariDecryptor(password).Decrypt(bytes, CalamariMode.Warn).ShouldContain(Secret);
        new CalamariDecryptor(password).Decrypt(bytes, CalamariMode.Off).ShouldContain(Secret);
    }

    [Fact]
    public void ReceiverUnawareOverload_IsByteIdenticalInPrefixToToday_V1UnlessStrict()
    {
        var variables = Variables();

        var (_, sensitive, _) = ScriptExecutionHelper.CreateVariableFileContents(variables);
        var (_, sensitiveNull, _) = ScriptExecutionHelper.CreateVariableFileContents(variables, null);

        Encoding.ASCII.GetString(sensitive, 0, 4).ShouldBe("IV__");
        Encoding.ASCII.GetString(sensitiveNull, 0, 4).ShouldBe("IV__");
    }

    private static void AssertReadByBothDecryptors(byte[] bytes, string password)
    {
        new CalamariDecryptor(password).Decrypt(bytes, CalamariMode.Strict).ShouldContain(Secret);

        var workDir = Path.Combine(Path.GetTempPath(), $"s08-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);

        try
        {
            File.WriteAllBytes(Path.Combine(workDir, "sensitiveVariables.json"), bytes);
            File.WriteAllText(Path.Combine(workDir, "sensitiveVariables.json.key"), password);

            TentacleDecryptor.ExtractSensitiveValues(workDir).ShouldContain(Secret);
        }
        finally
        {
            Directory.Delete(workDir, true);
        }
    }

    private static (byte[] Bytes, string Password) Produce(SensitiveVariableFormat format)
    {
        var (_, sensitive, password) = ScriptExecutionHelper.CreateVariableFileContents(Variables(), format);

        return (sensitive, password);
    }

    private static List<VariableDto> Variables() => new() { new VariableDto { Name = "Token", Value = Secret, IsSensitive = true } };

    private static SensitiveVariableFormatResolver ResolverFor(string version)
    {
        var cache = new InMemoryMachineRuntimeCapabilitiesCache();
        cache.Store(5, new Dictionary<string, string>(), version);

        return ResolverWith(cache, EnforcementMode.Warn);
    }

    private static SensitiveVariableFormatResolver ResolverWith(IMachineRuntimeCapabilitiesCache cache, EnforcementMode mode) => new(cache, () => mode);
}
