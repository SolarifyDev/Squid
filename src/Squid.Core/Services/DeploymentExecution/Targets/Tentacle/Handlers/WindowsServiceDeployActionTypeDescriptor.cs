using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using static Squid.Core.Services.DeploymentExecution.Handlers.ActionPropertySpecs;

namespace Squid.Core.Services.DeploymentExecution.Tentacle.Handlers;

/// <summary>
/// Spec of <see cref="WindowsServiceDeployActionHandler"/>. Every service key is one of <see cref="WindowsServiceDeployScriptBuilder.RecognisedProperties"/>;
/// defaults and accepted values are the embedded PowerShell script's. The package comes from Package.SourcePath or the release's package.
/// </summary>
public sealed class WindowsServiceDeployActionTypeDescriptor : IActionTypeDescriptor
{
    internal const string SpecificUser = "SpecificUser";

    public static readonly ActionTypeSpec Definition = new()
    {
        Type = SpecialVariables.ActionTypes.DeployWindowsService,
        Aliases = [SpecialVariables.ActionTypeAliases.WindowsService],
        DisplayName = "Deploy a Windows Service",
        Summary = "Install or reconfigure a Windows service from a package on a Windows Tentacle, then start or stop it.",
        Category = ActionTypeCategory.Windows,
        Scope = ActionTypeScope.Target,
        TargetKinds = [ActionTargetKind.TentacleListening, ActionTargetKind.TentaclePolling],
        RunsOn = ActionRunsOn.Target,
        Package = ActionPackageModel.Action,
        Properties =
        [
            IntKey(SpecialVariables.Action.PackageFeedId, "Set the id of the feed that holds the service package."),
            StringKey(SpecialVariables.Action.PackageId, "Set the package id; the release picks its version."),
            BoolKey(WindowsServiceDeployProperties.CreateOrUpdateService, "Set False to skip creating or reconfiguring the service.", True),
            StringKey(WindowsServiceDeployProperties.ServiceName, "Set the Windows service name.").RequiredWhen(WindowsServiceDeployProperties.CreateOrUpdateService, True),
            StringKey(WindowsServiceDeployProperties.DisplayName, "Set the display name; unset uses the service name."),
            TextKey(WindowsServiceDeployProperties.Description, "Set the service description."),
            PathKey(WindowsServiceDeployProperties.ExecutablePath, "Set the service executable, relative to the package root or absolute.").RequiredWhen(WindowsServiceDeployProperties.CreateOrUpdateService, True),
            StringKey(WindowsServiceDeployProperties.Arguments, "Set the arguments passed to the executable."),
            EnumKey(WindowsServiceDeployProperties.ServiceAccount, "Choose the account the service runs as.", "LocalSystem", Value("LocalSystem"), Value("NetworkService"), Value("LocalService"), Value(SpecificUser, "Specific user")),
            StringKey(WindowsServiceDeployProperties.CustomAccountName, "Set the account as DOMAIN\\user or .\\user.").RequiredWhen(WindowsServiceDeployProperties.ServiceAccount, SpecificUser),
            StringKey(WindowsServiceDeployProperties.CustomAccountPassword, "Set the account password; reference a sensitive variable.").RequiredWhen(WindowsServiceDeployProperties.ServiceAccount, SpecificUser).AsSecret(),
            EnumKey(WindowsServiceDeployProperties.StartMode, "Choose how the service starts.", "Automatic", Value("Automatic"), Value("Manual"), Value("Disabled")),
            EnumKey(WindowsServiceDeployProperties.DesiredStatus, "Choose the state to leave the service in.", "Started", Value("Started"), Value("Stopped")),
            TextKey(WindowsServiceDeployProperties.Dependencies, "List services this one depends on, one per line or comma-separated."),
            PathKey(WindowsServiceDeployProperties.PackageSourcePath, "Set an extracted package directory already on the target instead of the release's package."),
            PathKey(WindowsServiceDeployProperties.PackageExtractTo, "Set where to copy the package before installing."),
            BoolKey(WindowsServiceDeployProperties.PackagePurgeBeforeExtract, "Set True to empty ExtractTo first.")
        ],
        Example = new Dictionary<string, string>
        {
            [SpecialVariables.Action.PackageFeedId] = "1",
            [SpecialVariables.Action.PackageId] = "order-worker",
            [WindowsServiceDeployProperties.ServiceName] = "OrderWorker",
            [WindowsServiceDeployProperties.ExecutablePath] = "OrderWorker.exe"
        },
        Status = ActionTypeStatus.Supported
    };

    public ActionTypeSpec Spec => Definition;
}
