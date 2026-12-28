using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using static Squid.Core.Services.DeploymentExecution.Handlers.ActionPropertySpecs;

namespace Squid.Core.Services.DeploymentExecution.Handlers;

/// <summary>Spec of <see cref="RunScriptActionHandler"/>.</summary>
public sealed class RunScriptActionTypeDescriptor : IActionTypeDescriptor
{
    /// <summary>The languages some transport runs (C# and F# parse but no transport accepts them). Empty or unknown values run as Bash.</summary>
    internal static readonly PropertyAllowedValue[] RunnableSyntaxes = [Value(SpecialVariables.ScriptSyntax.Bash), Value(SpecialVariables.ScriptSyntax.PowerShell), Value(SpecialVariables.ScriptSyntax.Python)];

    public static readonly ActionTypeSpec Definition = new()
    {
        Type = SpecialVariables.ActionTypes.Script,
        DisplayName = "Run a Script",
        Summary = "Run an inline script on each target, or on the Squid server when the step runs on the server.",
        Category = ActionTypeCategory.Script,
        Scope = ActionTypeScope.Target,
        TargetKinds = [ActionTargetKind.Server, ActionTargetKind.Ssh, ActionTargetKind.TentacleListening, ActionTargetKind.TentaclePolling, ActionTargetKind.KubernetesApi, ActionTargetKind.KubernetesAgent],
        RunsOn = ActionRunsOn.Target,
        Package = ActionPackageModel.None,
        Properties =
        [
            ScriptKey(SpecialVariables.Action.ScriptBody, "Enter the script to run; a blank script fails the step.").Required(),
            EnumKey(SpecialVariables.Action.ScriptSyntax, "Choose the script language; Python runs only on the Server and SSH targets; empty or unknown runs as Bash.", SpecialVariables.ScriptSyntax.Bash, RunnableSyntaxes),
            StringKey(SpecialVariables.Action.ScriptVariablesFilePrefix, $"Send the variables with this name prefix as the file {ScriptVariablesFile.FileName} beside the script: per line a name, a space and the value in Base64.")
        ],
        Example = new Dictionary<string, string> { [SpecialVariables.Action.ScriptBody] = "echo \"Hello from Squid\"", [SpecialVariables.Action.ScriptSyntax] = SpecialVariables.ScriptSyntax.Bash },
        Status = ActionTypeStatus.Supported
    };

    public ActionTypeSpec Spec => Definition;
}
