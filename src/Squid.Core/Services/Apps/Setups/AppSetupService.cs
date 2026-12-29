using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Identity.Acting;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Databases;
using Squid.Core.Services.Publishing.OwnSteps;
using Squid.Core.Services.Publishing.PublicValueChecks;
using Squid.Core.Settings.Apps;
using Squid.Message.Commands.Apps;
using Squid.Message.Commands.Deployments.ServerTask;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Publishing;
using Squid.Message.Requests.Apps;
using Squid.Message.Response;

namespace Squid.Core.Services.Apps.Setups;

public interface IAppSetupService : IScopedDependency
{
    /// <summary>Keeps what is to be published and who asked, and answers at once; a server takes it from there.</summary>
    Task<AppSetupDto> StartAsync(StartAppSetupCommand command, CancellationToken ct);

    Task<AppSetupDto> GetAsync(int spaceId, int runId, CancellationToken ct);

    Task<PagedResult<AppSetupDto>> ListAsync(ListAppSetupsRequest request, CancellationToken ct);

    Task<AppSetupDto> CancelAsync(int spaceId, int runId, CancellationToken ct);
}

public sealed class AppSetupService(IAppSetupStore store, IAppSetupDataProvider data, IAppSetupQueue queue, IAppSetupVariables variables, IAppSetupSources sources, IAppSetupPublicValues publicValues, IPublicValueGuard guard, IOwnStepsGuard ownSteps, IKeptFolderGuard keptFolder, IAppDatabaseGuard databaseGuard, IPublishedProjectDataProvider publishedProjects, IAppPlacementDataProvider apps, IActingPersonReader people, ICurrentUser currentUser, IMediator mediator, AppSetupSetting setting) : IAppSetupService
{
    public async Task<AppSetupDto> StartAsync(StartAppSetupCommand command, CancellationToken ct)
    {
        var run = await BuildRunAsync(command, people.Current(command.SpaceId.GetValueOrDefault()), ct).ConfigureAwait(false);
        var confirmed = await ConfirmPublicValuesAsync(command, ct).ConfigureAwait(false);
        var id = await AddAsync(run, command, confirmed, ct).ConfigureAwait(false);

        await guard.RecordAsync(confirmed, ct).ConfigureAwait(false);

        queue.Continue(id);

        return AppSetupProjection.Describe(await data.FindAsync(id, ct).ConfigureAwait(false));
    }

    // The run goes on without whoever started it, and takes "replace" as said by a person. So it is kept only when that was checked, about steps there are.
    private async Task<string> CheckedStepsAnswerAsync(StartAppSetupCommand command, CancellationToken ct)
    {
        if (command.Steps != PublishStepsAnswers.Replace) return command.Steps;

        var app = command.ProjectId is { } projectId ? await apps.FindAppAsync(command.SpaceId.GetValueOrDefault(), projectId, ct).ConfigureAwait(false) : null;

        return app != null && await ownSteps.EnsureReplaceableAsync(app, command.StepsSha256, ct).ConfigureAwait(false) ? command.Steps : null;
    }

    // As with the steps: what the run asks for later counts as said by a person.
    private async Task<string> CheckedKeepFolderAsync(StartAppSetupCommand command, CancellationToken ct)
    {
        if (command.KeepFolder == null || command.ProjectId is not { } projectId) return command.KeepFolder;

        var app = await apps.FindAppAsync(command.SpaceId.GetValueOrDefault(), projectId, ct).ConfigureAwait(false);
        var kept = app == null ? [] : await publishedProjects.FindEnvironmentVariableValuesAsync(app.VariableSetId, KeptFilesOfRelease.Variable, ct).ConfigureAwait(false);

        foreach (var before in kept.Values) keptFolder.EnsureMayChange(before, command.KeepFolder);

        return command.KeepFolder;
    }

    // Of a new app too: making one is for a person to decide. In which environment the run publishes is only known then, so what nobody decided is not kept: the app stays there as it is.
    private async Task<string> CheckedDatabaseAsync(StartAppSetupCommand command, CancellationToken ct)
    {
        if (command.Database == null) return null;

        var app = command.ProjectId is { } projectId ? await apps.FindAppAsync(command.SpaceId.GetValueOrDefault(), projectId, ct).ConfigureAwait(false) : null;
        var stored = app == null ? [] : await publishedProjects.FindEnvironmentVariableValuesAsync(app.VariableSetId, KeptFilesOfRelease.DatabaseVariable, ct).ConfigureAwait(false);

        if (stored.Count == 0) databaseGuard.EnsureMayChange(null, command.Database);

        foreach (var before in stored.Values) databaseGuard.EnsureMayChange(before, command.Database);

        return databaseGuard.IsPersonThere ? command.Database : null;
    }

    // There is no file to ask about before the repository is read, and none of the files a build takes public values from is taken from one. Publishing asks again, whatever the version holds.
    private async Task<IReadOnlyList<PublicValueConfirmation>> ConfirmPublicValuesAsync(StartAppSetupCommand command, CancellationToken ct) => command.SourceAddress != null ? [] : await publicValues.ConfirmAsync(command, ct).ConfigureAwait(false);

    // Two starts at the same moment may find the same name free. One gets it; the other looks again, unless it is the same address, and then it is refused as any second start is.
    private async Task<int> AddAsync(AppSetupRun run, StartAppSetupCommand command, IReadOnlyList<PublicValueConfirmation> confirmed, CancellationToken ct)
    {
        var limits = new AppSetupLimits(setting.MaxOpenPerPerson, setting.MaxOpenPerSpace, setting.MaxFetchingPerPerson, setting.MaxFetchingPerSpace, setting.MaxFetching);
        var extras = new AppSetupExtras(variables.Protect(command.Variables, run.SpaceId), confirmed);

        while (true)
        {
            if (await store.AddAsync(run, extras, limits, ct).ConfigureAwait(false) is { } id) return id;

            var taken = run.PackageId;

            if (AppSetupSources.IsNamedBySquid(command)) run.PackageId = await sources.FindPackageAsync(command, people.Current(run.SpaceId), ct).ConfigureAwait(false);

            if (run.PackageId == taken) throw await InProgressAsync(run, ct).ConfigureAwait(false);
        }
    }

    private async Task<AppSetupRun> BuildRunAsync(StartAppSetupCommand command, ActingPerson person, CancellationToken ct) => new()
    {
        SpaceId = person.SpaceId,
        UserId = person.UserId,
        ApiKeyId = person.ApiKeyId,
        SignInVersion = person.SignInVersion,
        ProjectId = command.ProjectId,
        Name = command.Name,
        MachineId = command.MachineId,
        PackageId = command.SourceAddress == null ? command.PackageId.Trim() : await sources.FindPackageAsync(command, person, ct).ConfigureAwait(false),
        Version = command.Version?.Trim(),
        Source = AppSetupSources.Of(command.SourceAddress, AppSetupSources.IsNamedBySquid(command)),
        ContainerPort = command.ContainerPort,
        HealthPath = command.HealthPath,
        KeepFolder = await CheckedKeepFolderAsync(command, ct).ConfigureAwait(false),
        Database = await CheckedDatabaseAsync(command, ct).ConfigureAwait(false),
        DatabaseVariable = command.DatabaseVariable,
        PackageSha256 = command.PackageSha256,
        WithoutPackageScripts = command.WithoutPackageScripts,
        Steps = await CheckedStepsAnswerAsync(command, ct).ConfigureAwait(false),
        StepsSha256 = command.StepsSha256,
        MaxPublishes = setting.MaxPublishes,
        ApprovedUntil = DateTimeOffset.UtcNow + setting.ApprovedFor
    };

    private async Task<AppSetupInProgressException> InProgressAsync(AppSetupRun run, CancellationToken ct)
    {
        var other = await data.FindOpenAsync(run.SpaceId, run.PackageId, ct).ConfigureAwait(false);
        var isVisible = other != null && await IsVisibleAsync(other.Run, ct).ConfigureAwait(false);

        return new AppSetupInProgressException(run.PackageId, isVisible ? other.Run.Id : null);
    }

    public async Task<AppSetupDto> GetAsync(int spaceId, int runId, CancellationToken ct) => AppSetupProjection.Describe(await LoadVisibleAsync(spaceId, runId, ct).ConfigureAwait(false));

    public async Task<PagedResult<AppSetupDto>> ListAsync(ListAppSetupsRequest request, CancellationToken ct)
    {
        var (total, items) = await data.ListAsync(request, currentUser.Id, ct).ConfigureAwait(false);

        return new PagedResult<AppSetupDto> { Items = items.Select(AppSetupProjection.Describe).ToList(), TotalCount = total };
    }

    public async Task<AppSetupDto> CancelAsync(int spaceId, int runId, CancellationToken ct)
    {
        var state = await LoadVisibleAsync(spaceId, runId, ct).ConfigureAwait(false);

        if (!AppSetupProjection.IsOver(state.Run.Status) && !await store.TryCancelAsync(runId, ct).ConfigureAwait(false))
            await CancelDeploymentAsync(runId, ct).ConfigureAwait(false);

        return AppSetupProjection.Describe(await data.FindAsync(runId, ct).ConfigureAwait(false));
    }

    // Sent as the message the task's own page sends, so it asks for the same permission. The run ends when the task does.
    private async Task CancelDeploymentAsync(int runId, CancellationToken ct)
    {
        var state = await data.FindAsync(runId, ct).ConfigureAwait(false);

        if (state == null || AppSetupProjection.IsOver(state.Run.Status)) return;

        var taskId = state.Attempt?.TaskId ?? throw new AppSetupBusyException(runId);

        await mediator.SendAsync<CancelServerTaskCommand, CancelServerTaskResponse>(new CancelServerTaskCommand { TaskId = taskId }, ct).ConfigureAwait(false);
    }

    private async Task<AppSetupState> LoadVisibleAsync(int spaceId, int runId, CancellationToken ct)
    {
        var state = await data.FindAsync(runId, ct).ConfigureAwait(false);

        if (state == null || state.Run.SpaceId != spaceId || !await IsVisibleAsync(state.Run, ct).ConfigureAwait(false))
            throw new DeploymentEntityNotFoundException("Run", runId);

        return state;
    }

    // Whoever may see the app sees its runs. Without an app there is nothing whose access could be asked, so only whoever started it does.
    private async Task<bool> IsVisibleAsync(AppSetupRun run, CancellationToken ct)
    {
        if (run.ProjectId == null) return currentUser.IsInternal || run.UserId == currentUser.Id;

        return await data.IsVisibleAsync(run.Id, ct).ConfigureAwait(false);
    }
}
