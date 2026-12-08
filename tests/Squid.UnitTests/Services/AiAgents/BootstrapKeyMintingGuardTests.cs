using System.IO;
using System.Linq;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Messaging;
using Squid.Message.Commands.Machine;
using Squid.Message.Commands.SystemAdmin;
using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Models.AiAgents;

namespace Squid.UnitTests.Services.AiAgents;

/// <summary>
/// An install script carries the shared install bootstrap key (minted on first use, returned as is afterwards), and that key registers machines.
/// An AI agent must never get one: every message that hands one out is High, and is sent only by a legacy route, so no plan can hold it and the
/// gate answers an agent 403 NotAvailableToAiAgents (its route table side is pinned by the E2E plannability guard). Rotating the key stays
/// HumanOnly. The source scan makes a new minting site a deliberate edit of this list.
/// </summary>
public class BootstrapKeyMintingGuardTests
{
    private static readonly Type[] HandsOutTheBootstrapKey = [typeof(GenerateTentacleInstallScriptCommand), typeof(GenerateKubernetesAgentInstallScriptCommand)];

    private static readonly string[] MintingSources = ["MachineScriptService.Install.cs", "MachineScriptService.Tentacle.cs"];

    [Fact]
    public void BootstrapKeysAreMinted_OnlyByTheInstallScriptServices()
    {
        var core = Path.Combine(RepoRoot(), "src", "Squid.Core");
        var minting = Directory.EnumerateFiles(core, "*.cs", SearchOption.AllDirectories).Where(f => File.ReadAllText(f).Contains("CreateApiKeyAsync(CurrentUsers.InternalUser.Id")).Select(Path.GetFileName).Order(StringComparer.Ordinal);

        minting.ToArray().ShouldBe(MintingSources, customMessage: "a new place that mints the install bootstrap key must have its messages added to the list above and pinned High");
    }

    [Theory]
    [MemberData(nameof(Messages))]
    public void AMessageHandingOutTheKey_IsHigh_SoAnAiAgentIsNeverLetThroughDirectly(Type message)
    {
        MessageMetadata.RiskOf(message).ShouldBe(ChangeRisk.High);

        foreach (var mode in Enum.GetValues<MediumRiskMode>())
        {
            var facts = new AgentCallFacts(AgentRiskPolicy.KindWhenSent(message), AgentAccess.Enabled, mode, AgentRiskPolicy.EffectiveRisk(MessageMetadata.RiskOf(message), false), false, true);

            AgentRiskPolicy.Decide(facts).ShouldBe(AgentGateVerdict.NotAvailable, "not plannable (legacy route only): an agent is refused outright");
            AgentRiskPolicy.Decide(facts with { Plannable = true }).ShouldBe(AgentGateVerdict.PlanRequired, "were it ever given a canonical route, only a confirmed High plan could send it");
        }
    }

    [Fact]
    public void RotatingTheKey_StaysHumanOnly()
    {
        MessageMetadata.IsHumanOnly(typeof(RotateBootstrapApiKeyCommand)).ShouldBeTrue();
    }

    public static IEnumerable<object[]> Messages() => HandsOutTheBootstrapKey.Select(t => new object[] { t });

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);

        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, ".git")) && !File.Exists(Path.Combine(dir.FullName, ".git"))) dir = dir.Parent;

        return dir?.FullName ?? throw new InvalidOperationException("Could not locate .git — test must run inside the Squid repo working tree");
    }
}
