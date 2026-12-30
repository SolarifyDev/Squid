using Squid.Core.Services.DeploymentExecution.Intents;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.DeploymentExecution.Rendering;
using Squid.Core.Services.DeploymentExecution.Rendering.Exceptions;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Script.Files;
using Squid.Core.Services.DeploymentExecution.Ssh.Packages;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.Core.Services.DeploymentExecution.Ssh.Rendering;

public sealed class SshIntentRenderer : IIntentRenderer
{
    public CommunicationStyle CommunicationStyle => CommunicationStyle.Ssh;

    public bool CanRender(ExecutionIntent intent) => intent is not null;

    public Task<ScriptExecutionRequest> RenderAsync(ExecutionIntent intent, IntentRenderContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(intent);
        ArgumentNullException.ThrowIfNull(context);

        return intent switch
        {
            RunScriptIntent runScript => Task.FromResult(RenderRunScript(runScript, context)),
            DeployPackageIntent deployPackage => Task.FromResult(RenderDeployPackage(deployPackage, context)),
            _ => throw new IntentRenderingException(CommunicationStyle, intent, $"SshIntentRenderer has no native renderer for intent '{intent.Name}' ({intent.GetType().Name}).")
        };
    }

    private static ScriptExecutionRequest RenderRunScript(RunScriptIntent intent, IntentRenderContext context)
    {
        return new ScriptExecutionRequest
        {
            ScriptBody = intent.ScriptBody,
            Syntax = intent.Syntax,
            StepName = intent.StepName,
            ActionName = intent.ActionName,
            ExecutionMode = ExecutionMode.DirectScript,
            ContextPreparationPolicy = ContextPreparationPolicy.Apply,
            PayloadKind = PayloadKind.None,
            DeploymentFiles = new DeploymentFileCollection(intent.Assets),
            Variables = context.EffectiveVariables.ToList(),
            Machine = context.Target.Machine,
            EndpointContext = context.Target.EndpointContext,
            ServerTaskId = context.ServerTaskId,
            ReleaseVersion = context.ReleaseVersion,
            Timeout = intent.Timeout ?? context.StepTimeout,
            PackageReferences = context.PackageReferences.ToList()
        };
    }

    private static ScriptExecutionRequest RenderDeployPackage(DeployPackageIntent intent, IntentRenderContext context)
    {
        var acquired = context.PackageReferences
            .FirstOrDefault(p => string.Equals(p.PackageId, intent.Package.PackageId, StringComparison.OrdinalIgnoreCase)
                                 && string.Equals(p.Version, intent.Package.Version, StringComparison.OrdinalIgnoreCase))
            ?? throw new IntentRenderingException(CommunicationStyle.Ssh, intent,
                $"No acquired package for {intent.Package.PackageId} v{intent.Package.Version}.");

        if (string.Equals(intent.InstallationDirectoryMode, "Custom", StringComparison.OrdinalIgnoreCase))
            PackageInstallationPath.ValidateCustomPath(intent.CustomInstallationDirectory, windowsRules: false);

        var archiveFileName = !string.IsNullOrWhiteSpace(acquired.LocalPath)
            ? Path.GetFileName(acquired.LocalPath)
            : string.Empty;

        static string Var(List<VariableDto> vars, string name)
            => vars.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase))?.Value
               ?? string.Empty;

        static bool Flag(List<VariableDto> vars, string name)
            => string.Equals(Var(vars, name), "True", StringComparison.OrdinalIgnoreCase)
               || string.Equals(Var(vars, name), "true", StringComparison.OrdinalIgnoreCase);

        static int IntVar(List<VariableDto> vars, string name)
            => int.TryParse(Var(vars, name), out var n) ? n : 0;

        var variablesList = context.EffectiveVariables.ToList();
        EnsureUnsupportedConfigRewriteFlagsAreOff(variablesList, intent);

        // Without a working directory the variable reads "~/.squid/Packages", which a quoted path in the script does not expand; empty has the script use $HOME, where the package was uploaded.
        var packageBaseDirectory = string.IsNullOrWhiteSpace(Var(variablesList, SpecialVariables.Ssh.RemoteWorkingDirectory)) ? string.Empty : Var(variablesList, SpecialVariables.Ssh.PackageBaseDirectory);

        var script = SshPackageDeploymentScriptBuilder.Build(new SshPackageDeployScriptModel
        {
            ExpectedSha256 = acquired.Hash,
            Mode = intent.InstallationDirectoryMode,
            EnvironmentSegment = intent.PathSegments.EnvironmentName,
            ProjectSegment = intent.PathSegments.ProjectName,
            PackageSegment = intent.PathSegments.PackageId,
            VersionSegment = intent.PathSegments.Version,
            CustomInstallationDirectory = intent.CustomInstallationDirectory ?? string.Empty,
            PackageId = intent.Package.PackageId,
            PackageVersion = intent.Package.Version,
            ArchiveFileName = archiveFileName,
            PackageBaseDirectory = packageBaseDirectory,
            SkipIfAlreadyInstalled = Flag(variablesList, SpecialVariables.Action.PackageSkipIfAlreadyInstalled),
            PurgeBeforeInstall = Flag(variablesList, SpecialVariables.Action.PackagePurgeBeforeInstall),
            PreservePaths = Var(variablesList, SpecialVariables.Action.PackagePreservePaths),
            RetentionCount = IntVar(variablesList, SpecialVariables.Action.PackageRetentionCount),
            UseCurrentPointer = Flag(variablesList, SpecialVariables.Action.PackageUseCurrentPointer),
            // Default false when property is missing; only explicit True enables restore.
            RollbackOnFailure = string.Equals(Var(variablesList, SpecialVariables.Action.PackageRollbackOnFailure), "True", StringComparison.OrdinalIgnoreCase),
            RunPackageScripts = intent.RunPackageScripts
        });

        var variables = variablesList;
        void Set(string name, string value)
        {
            variables.RemoveAll(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));
            variables.Add(new VariableDto { Name = name, Value = value });
        }
        Set(SpecialVariables.Action.PackageId, intent.Package.PackageId);
        Set(SpecialVariables.Action.PackageVersion, intent.Package.Version);
        Set(SpecialVariables.Action.PackageFeedId, intent.Package.FeedId);
        Set(SpecialVariables.Action.InstallationDirectoryMode, intent.InstallationDirectoryMode);
        Set(SpecialVariables.Action.CustomInstallationDirectory, intent.CustomInstallationDirectory ?? string.Empty);

        return new ScriptExecutionRequest
        {
            ScriptBody = script,
            Syntax = ScriptSyntax.Bash,
            StepName = intent.StepName,
            ActionName = intent.ActionName,
            ActionType = SpecialVariables.ActionTypes.TentaclePackage,
            ExecutionMode = ExecutionMode.DirectScript,
            ContextPreparationPolicy = ContextPreparationPolicy.Apply,
            PayloadKind = PayloadKind.None,
            Variables = variables,
            Machine = context.Target.Machine,
            EndpointContext = context.Target.EndpointContext,
            ServerTaskId = context.ServerTaskId,
            ReleaseVersion = context.ReleaseVersion,
            Timeout = intent.Timeout ?? context.StepTimeout,
            PackageReferences = new List<PackageAcquisitionResult> { acquired }
        };
    }
    private static void EnsureUnsupportedConfigRewriteFlagsAreOff(
        IReadOnlyList<VariableDto> variables,
        DeployPackageIntent intent)
    {
        static bool Enabled(IReadOnlyList<VariableDto> vars, string name)
        {
            var value = vars.FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase))?.Value;
            return string.Equals(value, "True", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        }

        // SSH durable-install script currently stages/extracts/runs conventions only.
        // Config rewriters exist on the Calamari/Tentacle path; enabling them on SSH
        // must fail closed so operators never get a silent no-op rewrite.
        string[] unsupported =
        [
            // Four canonical rewrite enabled keys.
            SpecialVariables.Action.ConfigurationVariablesEnabled,
            SpecialVariables.Action.SubstituteInFilesEnabled,
            SpecialVariables.Action.JsonConfigVariablesEnabled,
            SpecialVariables.Action.ConfigurationTransformsEnabled,
            // Non-canonical Structured key still emitted by older deployments.
            SpecialVariables.Action.StructuredConfigurationVariablesEnabled,
            // IIS-legacy aliases that may still be set on shared action property bags.
            IISDeployProperties.ConfigurationVariablesEnabled,
            IISDeployProperties.SubstituteInFilesEnabled,
            IISDeployProperties.StructuredConfigurationVariablesEnabled,
            IISDeployProperties.ConfigurationTransformsEnabled
        ];

        foreach (var flag in unsupported)
        {
            if (!Enabled(variables, flag))
                continue;

            throw new IntentRenderingException(
                CommunicationStyle.Ssh,
                intent,
                $"Deploy a Package feature '{flag}' is not supported on SSH targets. " +
                "Disable the flag or deploy via Tentacle/Calamari until SSH config rewrite is implemented.");
        }
    }
}

