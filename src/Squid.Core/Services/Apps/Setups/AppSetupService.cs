using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Identity.Acting;
using Squid.Core.Services.Publishing.PublicValueChecks;
using Squid.Core.Settings.Apps;
using Squid.Message.Commands.Apps;
using Squid.Message.Commands.Deployments.ServerTask;
using Squid.Message.Models.Apps;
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

public sealed class AppSetupService(IAppSetupStore store, IAppSetupDataProvider data, IAppSetupQueue queue, IAppSetupVariables variables, IAppSetupPublicValues publicValues, IPublicValueGuard guard, IActingPersonReader people, ICurrentUser currentUser, IMediator mediator, AppSetupSetting setting) : IAppSetupService
{
    public async Task<AppSetupDto> StartAsync(StartAppSetupCommand command, CancellationToken ct)
    {
        var run = BuildRun(command, people.Current(command.SpaceId.GetValueOrDefault()));
        var confirmed = await publicValues.ConfirmAsync(command, ct).ConfigureAwait(false);
        var id = await store.AddAsync(run, new AppSetupExtras(variables.Protect(command.Variables, run.SpaceId), confirmed), new AppSetupLimits(setting.MaxOpenPerPerson, setting.MaxOpenPerSpace), ct).ConfigureAwait(false);

        if (id == null) throw await InProgressAsync(run, ct).ConfigureAwait(false);

        await guard.RecordAsync(confirmed, ct).ConfigureAwait(false);

        queue.Continue(id.Value);

        return AppSetupProjection.Describe(await data.FindAsync(id.Value, ct).ConfigureAwait(false));
    }

    private AppSetupRun BuildRun(StartAppSetupCommand command, ActingPerson person) => new()
    {
        SpaceId = person.SpaceId,
        UserId = person.UserId,
        ApiKeyId = person.ApiKeyId,
        SignInVersion = person.SignInVersion,
        ProjectId = command.ProjectId,
        Name = command.Name,
        MachineId = command.MachineId,
        PackageId = command.PackageId.Trim(),
        Version = command.Version.Trim(),
        ContainerPort = command.ContainerPort,
        HealthPath = command.HealthPath,
        PackageSha256 = command.PackageSha256,
        WithoutPackageScripts = command.WithoutPackageScripts,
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
