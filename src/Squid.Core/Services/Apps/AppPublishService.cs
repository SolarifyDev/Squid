using System.Globalization;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.Machines.Exceptions;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Utils;
using Squid.Message.Commands.Apps;
using Squid.Message.Commands.Deployments.LifeCycle;
using Squid.Message.Commands.Deployments.ProjectGroup;
using Squid.Message.Commands.Publishing;
using Squid.Message.Models.Deployments.LifeCycle;
using Squid.Message.Models.Deployments.ProjectGroup;
using Squid.Message.Models.Publishing;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.Core.Services.Apps;

public interface IAppPublishService : IScopedDependency
{
    /// <summary>
    /// Publishes a package version as an app on one server: works out the environment, roles, targets and port, then publishes it like any package
    /// (<see cref="IPublishService"/>). A new version goes where the app's last deployment went. A space that has no project group, or no lifecycle an app can start in, gets
    /// one, when the caller may create it.
    /// </summary>
    Task<PublishAppResponseData> PublishAsync(PublishAppCommand command, CancellationToken ct);
}

public sealed class AppPublishService(IAppPlacementDataProvider data, IPublishedProjectDataProvider publishedProjects, IPublishService publishing, IAppPackageGuard guard, IMediator mediator) : IAppPublishService
{
    private const string DefaultsName = "Apps";

    private AppPublishContext _ctx;

    public async Task<PublishAppResponseData> PublishAsync(PublishAppCommand command, CancellationToken ct)
    {
        _ctx = new AppPublishContext { Command = command, SpaceId = command.SpaceId.GetValueOrDefault() };

        await LoadAppAsync(ct).ConfigureAwait(false);
        await LoadLastPlacementAsync(ct).ConfigureAwait(false);
        await LoadServerAsync(ct).ConfigureAwait(false);
        EnsureServerUsable();
        await ResolveEnvironmentAsync(ct).ConfigureAwait(false);
        await ResolveRolesAsync(ct).ConfigureAwait(false);
        await EnsureProjectDefaultsAsync(ct).ConfigureAwait(false);
        await ResolveInputsAsync(ct).ConfigureAwait(false);

        var published = await publishing.PublishAsync(BuildPackageCommand(), new PublishPlacement(_ctx.MachineIds, _ctx.App?.Id, command.PackageSha256, command.SeenDeploymentId), ct).ConfigureAwait(false);

        return new PublishAppResponseData { ProjectId = published.ProjectId, EnvironmentId = _ctx.EnvironmentId, ReleaseId = published.ReleaseId, DeploymentId = published.DeploymentId, TaskId = published.TaskId };
    }

    private async Task LoadAppAsync(CancellationToken ct)
    {
        if (_ctx.Command.ProjectId is not { } projectId)
        {
            await guard.EnsureIsNoAppAsync(_ctx.SpaceId, _ctx.Command.PackageId, ct).ConfigureAwait(false);
            return;
        }

        _ctx.App = await data.FindAppAsync(_ctx.SpaceId, projectId, ct).ConfigureAwait(false) ?? throw new DeploymentEntityNotFoundException("App", projectId);

        var packageId = PublishedProjectMarker.TryParse(_ctx.App.Json).PackageId;

        if (!string.Equals(packageId, _ctx.Command.PackageId?.Trim(), StringComparison.OrdinalIgnoreCase))
            throw new RecipeInputInvalidException("packageId", $"a new version of {_ctx.App.Name} has to be uploaded as the package {packageId}");
    }

    private async Task LoadLastPlacementAsync(CancellationToken ct)
    {
        if (_ctx.App == null) return;

        _ctx.LastDeployment = await data.FindLastDeploymentAsync(_ctx.App.Id, ct).ConfigureAwait(false);

        if (_ctx.LastDeployment == null) return;

        _ctx.MachineIds = DeploymentTargetFinder.ParseTargetSelection(_ctx.LastDeployment.Json).SpecificMachineIds.ToList();

        if (_ctx.Command.MachineId is { } asked && _ctx.MachineIds.Count > 0 && !_ctx.MachineIds.Contains(asked))
            throw new AppServerChangeException(_ctx.App.Name);
    }

    // An app published by role runs on every target of its roles; it has no one server, and its next version goes to them all again.
    private async Task LoadServerAsync(CancellationToken ct)
    {
        if (_ctx.LastDeployment != null && _ctx.MachineIds.Count != 1) return;

        var machineId = _ctx.LastDeployment != null ? _ctx.MachineIds[0] : _ctx.Command.MachineId ?? throw new RecipeInputInvalidException("machineId", "choose the server the app runs on");

        _ctx.Server = await data.FindMachineAsync(_ctx.SpaceId, machineId, ct).ConfigureAwait(false) ?? throw new MachineNotFoundException(machineId);
        _ctx.MachineIds = [machineId];
    }

    private void EnsureServerUsable()
    {
        if (_ctx.Server != null && AppServerRules.ProblemOf(_ctx.Server) is { } problem)
            throw new AppServerNotUsableException(_ctx.Server.Name, problem);
    }

    // The environment of the last deployment, else the server's first one an app can start in. When no lifecycle starts in any of them, one is made for the first.
    private async Task ResolveEnvironmentAsync(CancellationToken ct)
    {
        if (_ctx.LastDeployment != null)
        {
            _ctx.EnvironmentId = _ctx.LastDeployment.EnvironmentId;
            return;
        }

        var environmentIds = DeploymentTargetFinder.ParseIds(_ctx.Server.EnvironmentIds).Order().ToList();

        foreach (var environmentId in environmentIds)
        {
            if (await publishedProjects.FirstLifecycleIdAsync(_ctx.SpaceId, environmentId, ct).ConfigureAwait(false) is not { } lifecycleId) continue;

            _ctx.EnvironmentId = environmentId;
            _ctx.LifecycleId = lifecycleId;
            return;
        }

        _ctx.EnvironmentId = environmentIds[0];
    }

    private async Task ResolveRolesAsync(CancellationToken ct)
    {
        _ctx.Roles = _ctx.App == null ? [] : await data.GetRolesAsync(_ctx.App.DeploymentProcessId, ct).ConfigureAwait(false);

        if (_ctx.Roles.Count == 0 && _ctx.Server != null) _ctx.Roles = [DeploymentTargetFinder.ParseRoles(_ctx.Server.Roles).Order(StringComparer.OrdinalIgnoreCase).First()];
    }

    // Sent as messages, so each asks for its own permission: a person who may not create one is told so.
    private async Task EnsureProjectDefaultsAsync(CancellationToken ct)
    {
        if (_ctx.App != null) return;

        if (await publishedProjects.FirstProjectGroupIdAsync(_ctx.SpaceId, ct).ConfigureAwait(false) == null)
            await mediator.SendAsync<CreateProjectGroupCommand, CreateProjectGroupResponse>(new CreateProjectGroupCommand { ProjectGroup = new CreateOrUpdateProjectGroupModel { Name = DefaultsName, Description = DefaultsName, SpaceId = _ctx.SpaceId } }, ct).ConfigureAwait(false);

        if (_ctx.LifecycleId == null)
            await mediator.SendAsync<CreateLifeCycleCommand, CreateLifeCycleResponse>(BuildLifecycleCommand(), ct).ConfigureAwait(false);
    }

    private CreateLifeCycleCommand BuildLifecycleCommand()
    {
        var name = $"{DefaultsName} {_ctx.EnvironmentId}";
        var lifecycle = new LifeCycleModel { Name = name, Slug = SlugGenerator.Generate(name), SpaceId = _ctx.SpaceId, ReleaseRetentionKeepForever = true, TentacleRetentionKeepForever = true };
        var phase = new LifecyclePhaseModel { Name = DefaultsName, OptionalDeploymentTargetIds = [_ctx.EnvironmentId] };

        return new CreateLifeCycleCommand { LifecyclePhase = new CreateOrUpdateLifeCycleModel { Lifecycle = lifecycle, Phases = [phase] } };
    }

    // What the request does not say stays as it is stored for the environment, so a new version keeps the app's port and settings.
    private async Task ResolveInputsAsync(CancellationToken ct)
    {
        await KeepInputAsync(PlanInputNames.HostPort, null, ct).ConfigureAwait(false);
        await KeepInputAsync(PlanInputNames.ContainerPort, _ctx.Command.ContainerPort?.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
        await KeepInputAsync(PlanInputNames.HealthPath, _ctx.Command.HealthPath, ct).ConfigureAwait(false);

        // Publishing itself remembers these, because an empty value means something there.
        if (_ctx.Command.KeepFolder != null) _ctx.Inputs[PlanInputNames.KeepFolder] = _ctx.Command.KeepFolder;
        if (_ctx.Command.Database != null) _ctx.Inputs[PlanInputNames.Database] = _ctx.Command.Database;
        if (_ctx.Command.DatabaseVariable != null) _ctx.Inputs[PlanInputNames.DatabaseVariable] = _ctx.Command.DatabaseVariable;
    }

    private async Task KeepInputAsync(string name, string given, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(given) && _ctx.App != null)
            given = await publishedProjects.FindEnvironmentVariableValueAsync(_ctx.App.VariableSetId, PlanInputVariables.Name(name), _ctx.EnvironmentId, ct).ConfigureAwait(false);

        if (!string.IsNullOrWhiteSpace(given)) _ctx.Inputs[name] = given;
    }

    private PublishPackageCommand BuildPackageCommand()
    {
        return new PublishPackageCommand
        {
            SpaceId = _ctx.SpaceId,
            PackageId = _ctx.Command.PackageId?.Trim(),
            Version = _ctx.Command.Version,
            ProjectName = _ctx.Command.Name,
            EnvironmentId = _ctx.EnvironmentId,
            LifecycleId = _ctx.LifecycleId,
            TargetRoles = _ctx.Roles,
            Inputs = _ctx.Inputs,
            Variables = _ctx.Command.Variables ?? [],
            ConfirmedPublicNames = _ctx.Command.ConfirmedPublicNames ?? [],
            WithoutPackageScripts = _ctx.Command.WithoutPackageScripts,
            Steps = _ctx.Command.Steps,
            StepsSha256 = _ctx.Command.StepsSha256
        };
    }

    private sealed class AppPublishContext
    {
        // Request
        public PublishAppCommand Command { get; init; }
        public int SpaceId { get; init; }

        // The app as it is
        public ProjectEntity App { get; set; }
        public Deployment LastDeployment { get; set; }

        // Placement
        public Machine Server { get; set; }
        public List<int> MachineIds { get; set; } = [];
        public int EnvironmentId { get; set; }
        public int? LifecycleId { get; set; }
        public List<string> Roles { get; set; } = [];
        public Dictionary<string, string> Inputs { get; } = new();
    }
}
