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

    /// <summary>Where the script text comes from: authored inline, read from a Git repository, or read from a package.</summary>
    internal static readonly PropertyAllowedValue[] ScriptSources =
    [
        Value(SpecialVariables.ScriptSources.Inline),
        Value(SpecialVariables.ScriptSources.GitRepository),
        Value(SpecialVariables.ScriptSources.Package)
    ];

    public static readonly ActionTypeSpec Definition = new()
    {
        Type = SpecialVariables.ActionTypes.Script,
        DisplayName = "Run a Script",
        Summary = "Run a script on each target or the server: inline, from a Git repository, or from a package.",
        Category = ActionTypeCategory.Script,
        Scope = ActionTypeScope.Target,
        TargetKinds = [ActionTargetKind.Server, ActionTargetKind.Ssh, ActionTargetKind.TentacleListening, ActionTargetKind.TentaclePolling, ActionTargetKind.KubernetesApi, ActionTargetKind.KubernetesAgent],
        RunsOn = ActionRunsOn.Target,
        Package = ActionPackageModel.None,
        Properties =
        [
            EnumKey(SpecialVariables.Action.ScriptSource, "Choose where the script comes from: Inline, GitRepository or Package.", SpecialVariables.ScriptSources.Inline, ScriptSources),
            ScriptKey(SpecialVariables.Action.ScriptBody, "Enter the inline script to run; a blank script fails the step.").RequiredWhen(SpecialVariables.Action.ScriptSource, SpecialVariables.ScriptSources.Inline),
            EnumKey(SpecialVariables.Action.ScriptSyntax, "Choose the script language; Python runs only on the Server and SSH targets; when empty, the Git or package file's extension picks it, otherwise Bash.", SpecialVariables.ScriptSyntax.Bash, RunnableSyntaxes),
            StringKey(SpecialVariables.Action.GitRepositoryUrl, "Set the HTTPS URL of the Git repository that holds the script.").RequiredWhen(SpecialVariables.Action.ScriptSource, SpecialVariables.ScriptSources.GitRepository),
            StringKey(SpecialVariables.Action.GitReference, "Set the branch, tag or commit SHA to read; defaults to main.") with { Default = "main" },
            PathKey(SpecialVariables.Action.ScriptPath, "Set the path of the script file inside the repository.").RequiredWhen(SpecialVariables.Action.ScriptSource, SpecialVariables.ScriptSources.GitRepository),
            IntKey(SpecialVariables.Action.PackageFeedId, "Set the id of the feed that holds the package when the source is Package.").RequiredWhen(SpecialVariables.Action.ScriptSource, SpecialVariables.ScriptSources.Package),
            StringKey(SpecialVariables.Action.PackageId, "Set the package id when the source is Package.").RequiredWhen(SpecialVariables.Action.ScriptSource, SpecialVariables.ScriptSources.Package),
            StringKey(SpecialVariables.Action.ScriptFileName, "Set the path of the script file inside the package when the source is Package.").RequiredWhen(SpecialVariables.Action.ScriptSource, SpecialVariables.ScriptSources.Package),
            StringKey(SpecialVariables.Action.ScriptVariablesFilePrefix, $"Send the variables with this name prefix as the file {ScriptVariablesFile.FileName} beside the script: per line a name, a space and the value in Base64.")
        ],
        Example = new Dictionary<string, string> { [SpecialVariables.Action.ScriptSource] = SpecialVariables.ScriptSources.Inline, [SpecialVariables.Action.ScriptBody] = "echo \"Hello from Squid\"", [SpecialVariables.Action.ScriptSyntax] = SpecialVariables.ScriptSyntax.Bash },
        Status = ActionTypeStatus.Supported
    };

    public ActionTypeSpec Spec => Definition;
}
