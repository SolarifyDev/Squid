using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Intents;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.DeploymentExecution.Kubernetes.Rendering;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.DeploymentExecution.Rendering;
using Squid.Core.Services.DeploymentExecution.Runtime;
using Squid.Core.Services.DeploymentExecution.Runtime.Bundles;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// A Run Script step on a Kubernetes target gets the runtime helper functions (set_squidvariable, new_squidartifact, fail_step, ... and their PowerShell
/// twins) in front of the user's script, as the SSH transport always did; before, the KubernetesApi and KubernetesAgent renderers ignored
/// <see cref="RunScriptIntent.InjectRuntimeBundle"/> and a script calling set_squidvariable failed with "command not found". Only the functions are
/// injected, never the SSH bundle's export of every deployment variable (a variable named PATH or KUBECONFIG would otherwise overwrite the real one).
/// </summary>
public class KubernetesRuntimeHelpersRenderingTests
{
    private const string UserScript = "echo USER-SCRIPT-MARKER";

    public static IEnumerable<object[]> Renderers() => new[] { new object[] { CommunicationStyle.KubernetesApi }, new object[] { CommunicationStyle.KubernetesAgent } };

    [Theory]
    [InlineData(CommunicationStyle.KubernetesApi, ScriptSyntax.Bash, "set_squidvariable() {")]
    [InlineData(CommunicationStyle.KubernetesAgent, ScriptSyntax.Bash, "set_squidvariable() {")]
    [InlineData(CommunicationStyle.KubernetesApi, ScriptSyntax.PowerShell, "function Set-SquidVariable {")]
    [InlineData(CommunicationStyle.KubernetesAgent, ScriptSyntax.PowerShell, "function Set-SquidVariable {")]
    public async Task RunScript_HelpersAreDefinedOnce_BeforeTheUserScript(CommunicationStyle style, ScriptSyntax syntax, string definition)
    {
        var body = await RenderAsync(style, Intent(syntax, inject: true));

        Count(body, definition).ShouldBe(1, "the helpers are injected exactly once (no double wrap)");
        body.IndexOf(definition, StringComparison.Ordinal).ShouldBeLessThan(body.IndexOf(UserScript, StringComparison.Ordinal), "the functions must be defined before the user script calls them");
    }

    [Theory]
    [InlineData(CommunicationStyle.KubernetesApi, ScriptSyntax.Bash)]
    [InlineData(CommunicationStyle.KubernetesAgent, ScriptSyntax.Bash)]
    [InlineData(CommunicationStyle.KubernetesApi, ScriptSyntax.PowerShell)]
    [InlineData(CommunicationStyle.KubernetesAgent, ScriptSyntax.PowerShell)]
    public async Task RunScript_InjectRuntimeBundleFalse_LeavesTheHelpersOut(CommunicationStyle style, ScriptSyntax syntax)
    {
        var body = await RenderAsync(style, Intent(syntax, inject: false));

        body.ShouldNotContain("set_squidvariable() {");
        body.ShouldNotContain("function Set-SquidVariable {");
        body.ShouldContain(UserScript);
    }

    [Theory]
    [MemberData(nameof(Renderers))]
    public async Task RunScript_Python_IsNotTouched(CommunicationStyle style)
    {
        var body = await RenderAsync(style, Intent(ScriptSyntax.Python, inject: true));

        body.ShouldBe(UserScript);
    }

    [Theory]
    [MemberData(nameof(Renderers))]
    public async Task RunScript_DeploymentVariablesAreNotExported(CommunicationStyle style)
    {
        var variables = new List<VariableDto> { new() { Name = "PATH", Value = "/nowhere" }, new() { Name = "KUBECONFIG", Value = "/tmp/other" } };

        var body = await RenderAsync(style, Intent(ScriptSyntax.Bash, inject: true), variables);

        body.ShouldNotContain("export PATH=");
        body.ShouldNotContain("export KUBECONFIG='/tmp/other'");
    }

    [Theory]
    [InlineData(ScriptSyntax.Bash)]
    [InlineData(ScriptSyntax.PowerShell)]
    public void Prepend_UsesTheSameHelperSourceAsTheSshBundle(ScriptSyntax syntax)
    {
        var helpers = syntax == ScriptSyntax.Bash ? BashRuntimeBundle.Helpers : PowerShellRuntimeBundle.Helpers;

        RuntimeHelperPreamble.Prepend(UserScript, syntax).ShouldStartWith(helpers.TrimEnd());
    }

    private static int Count(string text, string value) => text.Split(value).Length - 1;

    private static RunScriptIntent Intent(ScriptSyntax syntax, bool inject) => new() { Name = "run-script", StepName = "step-1", ActionName = "action-1", ScriptBody = UserScript, Syntax = syntax, InjectRuntimeBundle = inject };

    private static async Task<string> RenderAsync(CommunicationStyle style, RunScriptIntent intent, List<VariableDto> variables = null)
    {
        IIntentRenderer renderer = style == CommunicationStyle.KubernetesApi ? new KubernetesApiIntentRenderer(new KubernetesApiContextScriptBuilder()) : new KubernetesAgentIntentRenderer();

        var rendered = await renderer.RenderAsync(intent, Context(style, variables ?? new List<VariableDto>()), CancellationToken.None);

        return rendered.ScriptBody;
    }

    private static IntentRenderContext Context(CommunicationStyle style, List<VariableDto> variables) => new()
    {
        Target = new DeploymentTargetContext { Machine = new Machine { Id = 1, Name = "m1" }, CommunicationStyle = style, EndpointContext = new EndpointContext { EndpointJson = System.Text.Json.JsonSerializer.Serialize(new KubernetesApiEndpointDto { ClusterUrl = "https://k8s.example.com:6443", UsePodServiceAccount = true }) } },
        Step = new DeploymentStepDto { Name = "step-1" },
        EffectiveVariables = variables,
        VariableDictionary = VariableDictionaryFactory.Create(variables),
        ServerTaskId = 42,
        ReleaseVersion = "1.0.0",
        PackageReferences = new List<PackageAcquisitionResult>()
    };
}
