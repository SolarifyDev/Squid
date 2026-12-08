using System.IO;
using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Intents;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.DeploymentExecution.Kubernetes.Rendering;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.DeploymentExecution.Rendering;
using Squid.Core.Services.DeploymentExecution.Script.ServiceMessages;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Variable;
using static Squid.UnitTests.Services.Deployments.Kubernetes.KubectlContextScriptHarness;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// The seam, end to end without a cluster: the REAL Kubernetes renderers produce the script, REAL bash / pwsh run it (stub kubectl first on PATH, see
/// <see cref="KubectlContextScriptHarness"/>), and the REAL server <see cref="ServiceMessageParser"/> reads what it printed. A helper that prints a message
/// the parser cannot read, or a renderer that stops injecting the helpers, fails here although each side passes its own tests.
/// </summary>
[Collection(Squid.UnitTests.Support.KubectlContextScriptCollection.Name)]
public class KubernetesRuntimeHelpersScriptTests
{
    private const string BashScript = "set_squidvariable Greeting \"hello world, it's me\"\nset_squidvariable Token s3cret-value True\necho after-the-helpers";
    private const string PowerShellScript = "Set-SquidVariable -Name Greeting -Value \"hello world, it's me\"\nSet-SquidVariable -Name Token -Value 's3cret-value' -Sensitive $true\nWrite-Host after-the-helpers";

    [Theory]
    [InlineData(CommunicationStyle.KubernetesApi)]
    [InlineData(CommunicationStyle.KubernetesAgent)]
    public async Task Bash_SetSquidVariable_BecomesAnOutputVariableTheServerReads(CommunicationStyle style)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();

        await run.RunAsync(await RenderAsync(run, style, ScriptSyntax.Bash, BashScript));

        AssertOutputVariables(run);
    }

    [Theory]
    [InlineData(CommunicationStyle.KubernetesApi)]
    [InlineData(CommunicationStyle.KubernetesAgent)]
    public async Task PowerShell_SetSquidVariable_BecomesAnOutputVariableTheServerReads(CommunicationStyle style)
    {
        if (OperatingSystem.IsWindows() || FindPowerShell() == null) return;

        using var run = new KubectlContextScriptHarness();

        await run.RunPowerShellAsync(await RenderAsync(run, style, ScriptSyntax.PowerShell, PowerShellScript));

        AssertOutputVariables(run);
    }

    // A script that brought its own set_squidvariable (written before the helpers existed here) keeps using it: its definition comes after ours.
    [Theory]
    [InlineData(CommunicationStyle.KubernetesApi)]
    [InlineData(CommunicationStyle.KubernetesAgent)]
    public async Task Bash_AScriptsOwnSetSquidVariable_StillWins(CommunicationStyle style)
    {
        if (OperatingSystem.IsWindows()) return;

        using var run = new KubectlContextScriptHarness();
        var script = "set_squidvariable() { echo \"own-helper $1=$2\"; }\nset_squidvariable Greeting hi";

        await run.RunAsync(await RenderAsync(run, style, ScriptSyntax.Bash, script));

        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Stdout.ShouldContain("own-helper Greeting=hi");
        new ServiceMessageParser().ParseOutputVariables(Lines(run)).ShouldBeEmpty();
    }

    private static void AssertOutputVariables(KubectlContextScriptHarness run)
    {
        run.ExitCode.ShouldBe(0, run.Diagnostics());
        run.Stdout.ShouldContain("after-the-helpers");

        var variables = new ServiceMessageParser().ParseOutputVariables(Lines(run));

        variables["Greeting"].Value.ShouldBe("hello world, it's me", run.Diagnostics());
        variables["Greeting"].IsSensitive.ShouldBeFalse();
        variables["Token"].Value.ShouldBe("s3cret-value");
        variables["Token"].IsSensitive.ShouldBeTrue();
    }

    private static IEnumerable<string> Lines(KubectlContextScriptHarness run) => run.Stdout.Split('\n').Select(l => l.TrimEnd('\r'));

    private static async Task<string> RenderAsync(KubectlContextScriptHarness run, CommunicationStyle style, ScriptSyntax syntax, string script)
    {
        var saDir = Directory.CreateDirectory(Path.Combine(run.WorkDirectory, "serviceaccount")).FullName;
        await File.WriteAllTextAsync(Path.Combine(saDir, "token"), "pod-token");

        IIntentRenderer renderer = style == CommunicationStyle.KubernetesApi ? new KubernetesApiIntentRenderer(new KubernetesApiContextScriptBuilder()) : new KubernetesAgentIntentRenderer();
        var intent = new RunScriptIntent { Name = "run-script", StepName = "step-1", ActionName = "action-1", ScriptBody = script, Syntax = syntax, InjectRuntimeBundle = true };

        var rendered = await renderer.RenderAsync(intent, Context(style), CancellationToken.None);

        return RedirectPodServiceAccount(rendered.ScriptBody, saDir);
    }

    private static IntentRenderContext Context(CommunicationStyle style)
    {
        var variables = new List<VariableDto>();
        var endpoint = System.Text.Json.JsonSerializer.Serialize(new KubernetesApiEndpointDto { ClusterUrl = "https://k8s.example.com:6443", UsePodServiceAccount = true });

        return new IntentRenderContext
        {
            Target = new DeploymentTargetContext { Machine = new Machine { Id = 1, Name = "m1" }, CommunicationStyle = style, EndpointContext = new EndpointContext { TargetName = "prod-eks", EndpointJson = endpoint } },
            Step = new DeploymentStepDto { Name = "step-1" },
            EffectiveVariables = variables,
            VariableDictionary = VariableDictionaryFactory.Create(variables),
            ServerTaskId = 42,
            ReleaseVersion = "1.0.0",
            PackageReferences = new List<PackageAcquisitionResult>()
        };
    }
}
