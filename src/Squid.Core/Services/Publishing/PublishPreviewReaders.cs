using Squid.Core.Services.DeploymentExecution.Packages.Sources.BuiltIn;
using Squid.Core.Services.Deployments.Channels;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Deployments.LifeCycle;
using Squid.Core.Services.Deployments.Process.Action;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Publishing.AppDockerfiles;
using Squid.Core.Services.Publishing.Parts;

namespace Squid.Core.Services.Publishing;

/// <summary>
/// What the publish preview reads besides what publishing itself reads: the action type specs (to name a step's type and tell its secret keys), the
/// environment, its targets, the lifecycle a new release would follow, and the actions of an existing process.
/// </summary>
public sealed class PublishPreviewReaders(IActionTypeDescriptorRegistry actionTypes, IEnvironmentDataProvider environments, IMachineDataProvider machines, ILifecycleResolver lifecycles, ILifecycleProgressionEvaluator progression, IDeploymentActionDataProvider actions, IDeploymentActionPropertyDataProvider actionProperties, IDeploymentSnapshotService snapshots, IChannelDataProvider channels, IStoredPackageScripts storedScripts, IRunningParts runningParts, IAppDockerfileCheck dockerfiles) : IScopedDependency
{
    public IActionTypeDescriptorRegistry ActionTypes { get; } = actionTypes;

    public IEnvironmentDataProvider Environments { get; } = environments;

    public IMachineDataProvider Machines { get; } = machines;

    public ILifecycleResolver Lifecycles { get; } = lifecycles;

    public ILifecycleProgressionEvaluator Progression { get; } = progression;

    public IDeploymentActionDataProvider Actions { get; } = actions;

    public IDeploymentActionPropertyDataProvider ActionProperties { get; } = actionProperties;

    public IDeploymentSnapshotService Snapshots { get; } = snapshots;

    public IChannelDataProvider Channels { get; } = channels;

    public IStoredPackageScripts StoredScripts { get; } = storedScripts;

    public IRunningParts RunningParts { get; } = runningParts;

    public IAppDockerfileCheck Dockerfiles { get; } = dockerfiles;
}
