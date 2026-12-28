using System.Linq;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using Xunit.Abstractions;

namespace Squid.UnitTests.Services.Deployments.Execution.ActionTypes;

/// <summary>
/// Every action property key the server reads at execution is declared in that action type's spec (or is one of the keys below that are not
/// step properties at all). Two complementary checks:
/// <list type="bullet">
/// <item>the handler probe (<see cref="ActionPropertyReadProbe"/>) runs each Supported type's handler and sees which keys change its intent
/// (and, for OpenClaw, records the keys its execution strategy looks up);</item>
/// <item>the source scan (<see cref="ActionPropertyKeySources"/>) lists the keys the renderers, script builders, Calamari and the PowerShell
/// scripts name, since they read properties as variables after the handler is done; each key must be declared by a type that consumer serves.</item>
/// </list>
/// A declared key that neither check sees is dead and fails the build. Declared keys only the source scan sees are written to the test output
/// as a warning: most are read later as variables, some only on a branch the probe's inputs do not reach.
/// </summary>
public class ActionPropertyReadGuardTests(ITestOutputHelper output)
{
    /// <summary>
    /// <c>Squid.Action.*</c> names that are read at execution but are not action properties, so no action type's spec declares them: the step
    /// properties every type shares (<see cref="StepCommonPropertySpecs"/>, the one list of them), and the variables below.
    /// </summary>
    internal static readonly IReadOnlySet<string> NotActionProperties = StepCommonPropertySpecs.StepPropertyKeys.Concat(new[]
        {
            // Variables a target's endpoint contributes (Kubernetes, SSH, OpenClaw endpoint contributors) or an operator sets as a project or
            // machine variable (CustomKubectlExecutable, SuppressEnvironmentLogging): read from the variable set, never written by a step.
            SpecialVariables.Kubernetes.ClusterUrl, SpecialVariables.Kubernetes.SkipTlsVerification, SpecialVariables.Kubernetes.ClusterCertificate, SpecialVariables.Kubernetes.OutputKubectlVersion,
            SpecialVariables.Kubernetes.CustomKubectlExecutable, SpecialVariables.Kubernetes.Namespace, SpecialVariables.Kubernetes.SuppressEnvironmentLogging,
            SpecialVariables.Ssh.Host, SpecialVariables.Ssh.Port, SpecialVariables.Ssh.Fingerprint, SpecialVariables.Ssh.RemoteWorkingDirectory, SpecialVariables.Ssh.ProxyType,
            SpecialVariables.Ssh.ProxyHost, SpecialVariables.Ssh.ProxyPort, SpecialVariables.Ssh.ProxyUsername, SpecialVariables.Ssh.ProxyPassword, SpecialVariables.Ssh.PackageBaseDirectory,
            SpecialVariables.OpenClaw.BaseUrl, SpecialVariables.OpenClaw.GatewayToken, SpecialVariables.OpenClaw.HooksToken,

            // Variables the server or Calamari sets during the deployment: the release's package version, where the package landed, and the
            // staged package's hash, path segments and original file name.
            SpecialVariables.Action.PackageVersion, SpecialVariables.Action.InstallationDirectoryPath,
            "Squid.Action.Package.Hash", "Squid.Action.Package.OriginalPath", "Squid.Action.Package.Path.Environment", "Squid.Action.Package.Path.Project", "Squid.Action.Package.Path.Package", "Squid.Action.Package.Path.Version"
        })
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>The pipeline and the step-level handlers, which run for every action type.</summary>
    private static readonly string[] SharedPaths = new[] { "Handlers", "Pipeline", "Variables", "Packages", "Infrastructure", "Script", "Planning", "Intents", "Rendering", "Transport", "Filtering" }
        .Select(folder => $"src/Squid.Core/Services/DeploymentExecution/{folder}")
        .Append("src/Squid.Core/Services/Deployments/Process")
        .ToArray();

    /// <summary>
    /// Each consumer of action properties: its source folders and the action types it serves (by target kind). Handler folders are included, so a
    /// key read only on a branch the probe misses is still named.
    /// </summary>
    internal static readonly IReadOnlyList<Consumer> Consumers =
    [
        new("Kubernetes", ["src/Squid.Core/Services/DeploymentExecution/Targets/Kubernetes"], s => s.TargetKinds.Contains(ActionTargetKind.KubernetesApi)),
        new("OpenClaw", ["src/Squid.Core/Services/DeploymentExecution/Targets/OpenClaw"], s => s.TargetKinds.Contains(ActionTargetKind.OpenClaw)),
        new("Ssh", ["src/Squid.Core/Services/DeploymentExecution/Targets/Ssh"], s => s.TargetKinds.Contains(ActionTargetKind.Ssh)),
        new("Tentacle", ["src/Squid.Core/Services/DeploymentExecution/Targets/Tentacle", "src/Squid.Core/Resources/Deploy", "src/Squid.Calamari"], s => s.TargetKinds.Contains(ActionTargetKind.TentacleListening)),
        new("Shared", SharedPaths, s => s.Status == ActionTypeStatus.Supported)
    ];

    internal sealed record Consumer(string Name, string[] Paths, Func<ActionTypeSpec, bool> Serves);

    private static readonly Lazy<IReadOnlyDictionary<string, IReadOnlySet<string>>> KeysByConsumer = new(() => Consumers.ToDictionary(c => c.Name, c => (IReadOnlySet<string>)ActionPropertyKeySources.KeysByFile(c.Paths).Values.SelectMany(k => k).ToHashSet(StringComparer.Ordinal)));

    private static readonly Lazy<IReadOnlyDictionary<string, IReadOnlySet<string>>> HandlerReads = new(() => SupportedSpecs().ToDictionary(s => s.Type, ActionPropertyReadProbe.Reads));

    public static TheoryData<string> SupportedTypes()
    {
        var data = new TheoryData<string>();

        foreach (var spec in SupportedSpecs()) data.Add(spec.Type);

        return data;
    }

    public static TheoryData<string> ConsumerNames()
    {
        var data = new TheoryData<string>();

        foreach (var consumer in Consumers) data.Add(consumer.Name);

        return data;
    }

    // ── Handlers ──

    [Theory]
    [MemberData(nameof(SupportedTypes))]
    public void EveryKeyTheHandlerReads_IsDeclaredInItsSpec(string actionType)
    {
        var spec = ActionTypeCatalog.Spec(actionType);

        Undeclared(spec, HandlerReads.Value[actionType]).ShouldBeEmpty($"{actionType}'s handler reads these keys, but its spec does not declare them; add each to the type's descriptor with an accurate type, default and help line");
    }

    [Fact]
    public void HandlerProbe_SeesEveryExampleKeyOfASimpleType()
    {
        HandlerReads.Value[SpecialVariables.ActionTypes.Script].ShouldBe(
            [
                SpecialVariables.Action.ScriptBody,
                SpecialVariables.Action.ScriptPath,
                SpecialVariables.Action.ScriptFileName,
                SpecialVariables.Action.ScriptSyntax,
                SpecialVariables.Action.ScriptVariablesFilePrefix
            ],
            ignoreOrder: true);
        HandlerReads.Value[SpecialVariables.ActionTypes.Manual].ShouldBe([SpecialVariables.Action.ManualInstructions, SpecialVariables.Action.ManualResponsibleTeamIds], ignoreOrder: true);
    }

    [Fact]
    public void HandlerProbe_FlagsAKeyTheSpecStopsDeclaring()
    {
        var script = ActionTypeCatalog.Spec(SpecialVariables.ActionTypes.Script);
        var withoutBody = script with { Properties = script.Properties.Where(p => p.Key != SpecialVariables.Action.ScriptBody).ToList() };

        Undeclared(withoutBody, ActionPropertyReadProbe.Reads(withoutBody)).ShouldBe([SpecialVariables.Action.ScriptBody]);
    }

    [Fact]
    public void HandlerProbe_RecordsTheKeysTheOpenClawStrategyLooksUp_NotEveryForwardedKey()
    {
        var reads = HandlerReads.Value[SpecialVariables.ActionTypes.OpenClawWake];

        reads.ShouldContain(SpecialVariables.OpenClaw.PropWakeText);
        reads.ShouldContain(SpecialVariables.OpenClaw.PropWakeMode);
        reads.ShouldNotContain(SpecialVariables.OpenClaw.PropPrompt);
    }

    // ── Consumers that read keys as variables ──

    [Theory]
    [MemberData(nameof(ConsumerNames))]
    public void EveryKeyAConsumerNames_IsDeclaredByATypeItServes(string consumerName)
    {
        var consumer = Consumers.Single(c => c.Name == consumerName);
        var violations = ConsumerViolations(consumer, ActionTypeCatalog.Specs);

        violations.ShouldBeEmpty($"{consumerName} reads keys no action type it serves declares (file: keys). Declare each on the type that uses it, a step property in StepCommonPropertySpecs, or, if it is a variable no step sets, add it to NotActionProperties with the reason");
    }

    [Fact]
    public void SourceScan_FlagsAKeyNoServedSpecDeclares()
    {
        var tentacle = Consumers.Single(c => c.Name == "Tentacle");
        var specs = ActionTypeCatalog.Specs.Select(s => s with { Properties = s.Properties.Where(p => p.Key != SpecialVariables.Action.PackageRetentionCount).ToList() }).ToList();

        ConsumerViolations(tentacle, specs).ShouldContain(v => v.Contains(SpecialVariables.Action.PackageRetentionCount));
    }

    [Fact]
    public void SourceScan_ResolvesConstantsAndLiterals_AndSkipsPrefixes()
    {
        var keys = ActionPropertyKeySources.KeysByFile(["src/Squid.Core/Services/DeploymentExecution/Handlers/RunScriptActionHandler.cs", "src/Squid.Core/Services/DeploymentExecution/Targets/OpenClaw/Handlers/OpenClawIntentFactory.cs", "src/Squid.Calamari/Commands/Package/PackageInstallationCoordinator.cs"]);

        keys["src/Squid.Core/Services/DeploymentExecution/Handlers/RunScriptActionHandler.cs"].ShouldContain(SpecialVariables.Action.ScriptBody);
        keys["src/Squid.Core/Services/DeploymentExecution/Targets/OpenClaw/Handlers/OpenClawIntentFactory.cs"].ShouldBeEmpty();
        keys["src/Squid.Calamari/Commands/Package/PackageInstallationCoordinator.cs"].ShouldContain(SpecialVariables.Action.PackageRetentionCount);
    }

    // ── Declared but unread ──

    [Theory]
    [MemberData(nameof(SupportedTypes))]
    public void EveryDeclaredKey_IsReadByTheHandlerOrNamedByAConsumer(string actionType)
    {
        var spec = ActionTypeCatalog.Spec(actionType);
        var seen = HandlerReads.Value[actionType].Concat(ConsumerKeys(spec)).ToHashSet(StringComparer.OrdinalIgnoreCase);

        Unseen(spec, seen).ShouldBeEmpty($"{actionType} declares keys nothing on the server reads; remove them from the spec or wire the reader");
    }

    /// <summary>A warning, not a failure: keys the handler probe never saw change the intent. Most are read later as variables; some only on a branch the probe's inputs miss.</summary>
    [Fact]
    public void DeclaredKeysTheHandlerProbeNeverSees_AreReported()
    {
        foreach (var spec in SupportedSpecs())
        {
            var unseen = Unseen(spec, HandlerReads.Value[spec.Type]);

            if (unseen.Count > 0) output.WriteLine($"warning: {spec.Type}: the handler probe never saw {string.Join(", ", unseen)}");
        }
    }

    // ── Helpers ──

    private static IReadOnlyList<ActionTypeSpec> SupportedSpecs() => ActionTypeCatalog.Specs.Where(s => s.Status == ActionTypeStatus.Supported).ToList();

    private static List<string> Unseen(ActionTypeSpec spec, IReadOnlySet<string> seen) => spec.Properties.Where(p => !seen.Contains(p.Key) && !(p.Aliases ?? []).Any(seen.Contains)).Select(p => p.Key).ToList();

    private static List<string> Undeclared(ActionTypeSpec spec, IReadOnlySet<string> reads)
    {
        var declared = ActionPropertyReadProbe.Declared(spec);

        return reads.Where(k => !declared.Contains(k) && !NotActionProperties.Contains(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
    }

    private static List<string> ConsumerViolations(Consumer consumer, IEnumerable<ActionTypeSpec> specs)
    {
        var declared = specs.Where(consumer.Serves).SelectMany(ActionPropertyReadProbe.Declared).ToHashSet(StringComparer.OrdinalIgnoreCase);

        return ActionPropertyKeySources.KeysByFile(consumer.Paths)
            .Select(f => (File: f.Key, Keys: f.Value.Where(k => !declared.Contains(k) && !NotActionProperties.Contains(k)).OrderBy(k => k, StringComparer.Ordinal).ToList()))
            .Where(f => f.Keys.Count > 0)
            .Select(f => $"{f.File}: {string.Join(", ", f.Keys)}")
            .ToList();
    }

    private static IEnumerable<string> ConsumerKeys(ActionTypeSpec spec) => Consumers.Where(c => c.Serves(spec)).SelectMany(c => KeysByConsumer.Value[c.Name]);
}
