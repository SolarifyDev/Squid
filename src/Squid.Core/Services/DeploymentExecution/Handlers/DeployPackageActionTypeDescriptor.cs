using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using static Squid.Core.Services.DeploymentExecution.Handlers.ActionPropertySpecs;

namespace Squid.Core.Services.DeploymentExecution.Handlers;

/// <summary>
/// Spec of <see cref="DeployPackageActionHandler"/>. The handler reads the feed, package and directory keys; the install options and
/// config features are read by Calamari on Tentacle and by the SSH renderer (which rejects every config feature).
/// </summary>
public sealed class DeployPackageActionTypeDescriptor : IActionTypeDescriptor
{
    internal const string Versioned = "Versioned";
    internal const string Custom = "Custom";

    public static readonly ActionTypeSpec Definition = new()
    {
        Type = SpecialVariables.ActionTypes.TentaclePackage,
        DisplayName = "Deploy a Package",
        Summary = "Extract a feed package version into a directory on each Tentacle or SSH target.",
        Category = ActionTypeCategory.Package,
        Scope = ActionTypeScope.Target,
        TargetKinds = [ActionTargetKind.Ssh, ActionTargetKind.TentacleListening, ActionTargetKind.TentaclePolling],
        RunsOn = ActionRunsOn.Target,
        Package = ActionPackageModel.Action,
        Properties =
        [
            IntKey(SpecialVariables.Action.PackageFeedId, "Set the id of the feed that holds the package.").Required(),
            StringKey(SpecialVariables.Action.PackageId, "Set the package id; the release picks its version.").Required(),
            EnumKey(SpecialVariables.Action.InstallationDirectoryMode, "Choose Versioned (one folder per version) or Custom (CustomInstallationDirectory).", Versioned, Value(Versioned), Value(Custom)),
            PathKey(SpecialVariables.Action.CustomInstallationDirectory, "Set the directory to install into when the mode is Custom.").RequiredWhen(SpecialVariables.Action.InstallationDirectoryMode, Custom),
            BoolKey(SpecialVariables.Action.PackageSkipIfAlreadyInstalled, "Set True to skip the install when this version is already installed."),
            BoolKey(SpecialVariables.Action.PackagePurgeBeforeInstall, "Set True to empty the install directory before extracting."),
            BoolKey(SpecialVariables.Action.PackageUseCurrentPointer, "Set True to point a 'current' link at the new version (Versioned mode only)."),
            BoolKey(SpecialVariables.Action.PackageRollbackOnFailure, "Set True to restore the previous version when the install fails."),
            BoolKey(SpecialVariables.Action.PackageRunScripts, "Set False to leave the package's own PreDeploy and PostDeploy scripts unrun; without it they run."),
            IntKey(SpecialVariables.Action.PackageRetentionCount, "Set how many old versions to keep; 0 keeps all.", "0"),
            TextKey(SpecialVariables.Action.PackagePreservePaths, "List paths (one glob per line) to keep across installs."),
            BoolKey(SpecialVariables.Action.ConfigurationVariablesEnabled, "Set True to replace .config appSettings and connectionStrings from variables (Tentacle only).").WithAliases(IISDeployProperties.ConfigurationVariablesEnabled),
            BoolKey(SpecialVariables.Action.IgnoreVariableReplacementErrors, "Set True to skip .config files that fail to parse instead of failing."),
            BoolKey(SpecialVariables.Action.ConfigurationTransformsEnabled, "Set True to run *.Release.config and *.<Environment>.config transforms (Tentacle only).").WithAliases(IISDeployProperties.ConfigurationTransformsEnabled),
            StringKey(SpecialVariables.Action.ConfigurationTransformsEnvironmentName, "Set the environment name used to pick *.<Environment>.config transforms.").WithAliases(IISDeployProperties.ConfigurationTransformsEnvironmentName),
            TextKey(SpecialVariables.Action.ConfigurationTransformsAdditionalTransforms, "List extra 'transform.config => target.config' pairs, one per line.").WithAliases(IISDeployProperties.ConfigurationTransformsAdditional),
            BoolKey(SpecialVariables.Action.SubstituteInFilesEnabled, "Set True to replace #{Variable} tokens in TargetFiles (Tentacle only).").WithAliases(IISDeployProperties.SubstituteInFilesEnabled),
            TextKey(SpecialVariables.Action.SubstituteInFilesTargetFiles, "List the files (one glob per line) to substitute variables in.").WithAliases(IISDeployProperties.SubstituteInFilesTargetFiles),
            BoolKey(SpecialVariables.Action.SubstituteInFilesShouldFailDeploymentOnSubstitutionFails, "Set True to fail when a #{Variable} token has no matching variable."),
            BoolKey(SpecialVariables.Action.JsonConfigVariablesEnabled, "Set True to replace JSON leaf values from variables in Targets (Tentacle only).").WithAliases(IISDeployProperties.StructuredConfigurationVariablesEnabled),
            TextKey(SpecialVariables.Action.JsonConfigVariablesTargets, "List the JSON files (one glob per line) to update from variables.").WithAliases(IISDeployProperties.StructuredConfigurationVariablesTargets),
            BoolKey(SpecialVariables.Action.StructuredConfigurationVariablesEnabled, "Use JsonConfigVariables.Enabled instead; this legacy key only makes SSH targets fail.") with { Deprecated = true }
        ],
        Example = new Dictionary<string, string> { [SpecialVariables.Action.PackageFeedId] = "1", [SpecialVariables.Action.PackageId] = "my-app" },
        Status = ActionTypeStatus.Supported
    };

    public ActionTypeSpec Spec => Definition;
}
