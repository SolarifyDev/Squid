using System.Linq.Expressions;
using System.Text.Json;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Interruptions.Exceptions;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Deployments.ServerTask.Exceptions;
using Squid.Core.Services.Identity;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Services.Teams;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.Interruption;
using Squid.Message.Requests.Deployments.Interruption;
using Squid.Message.Response;

namespace Squid.Core.Services.Deployments.Interruptions;

public class CreateInterruptionRequest
{
    public int ServerTaskId { get; set; }
    public int DeploymentId { get; set; }
    public InterruptionType InterruptionType { get; set; }
    public int StepDisplayOrder { get; set; }
    public string StepName { get; set; }
    public string ActionName { get; set; }
    public string MachineName { get; set; }
    public string ErrorMessage { get; set; }
    public InterruptionForm Form { get; set; }
    public int SpaceId { get; set; }
    public string ResponsibleTeamIds { get; set; }
}

public interface IDeploymentInterruptionService : IScopedDependency
{
    Task<DeploymentInterruption> CreateInterruptionAsync(CreateInterruptionRequest request, CancellationToken ct = default);

    Task SubmitInterruptionAsync(int interruptionId, Dictionary<string, string> values, CancellationToken ct = default);

    Task TakeResponsibilityAsync(int interruptionId, string userId, CancellationToken ct = default);

    Task<InterruptionOutcome> WaitForInterruptionAsync(int interruptionId, CancellationToken ct);

    Task<DeploymentInterruption> GetInterruptionByIdAsync(int interruptionId, CancellationToken ct = default);

    Task<List<DeploymentInterruption>> GetPendingInterruptionsAsync(int serverTaskId, CancellationToken ct = default);

    /// <summary>One page of the task's pending interruptions in the request space, oldest first, each with what the current user may do about it.</summary>
    Task<PagedResult<InterruptionDto>> ListPendingInterruptionsAsync(ListTaskInterruptionsRequest request, CancellationToken ct = default);

    Task<DeploymentInterruption> FindResolvedInterruptionAsync(int serverTaskId, string stepName, string actionName, string machineName, CancellationToken ct = default);

    Task CancelPendingInterruptionsAsync(int serverTaskId, CancellationToken ct = default);
}

public class DeploymentInterruptionService(IRepository repository, IUnitOfWork unitOfWork, IServerTaskService serverTaskService, IInterruptionAuthorizationService authService, ICurrentUser currentUser, ITeamDataProvider teams, IScopedDbGate dbGate = null, ILiveSignal live = null) : IDeploymentInterruptionService
{
    // Parallel steps and targets look up and raise interruptions on the run's one scoped DbContext, so those two calls go through the gate.
    private readonly IScopedDbGate _dbGate = dbGate ?? new ScopedDbGate();

    private const int PollIntervalMs = 5000;

    public Task<DeploymentInterruption> CreateInterruptionAsync(CreateInterruptionRequest request, CancellationToken ct = default)
        => _dbGate.RunAsync(() => CreateGatedAsync(request, ct), ct);

    private async Task<DeploymentInterruption> CreateGatedAsync(CreateInterruptionRequest request, CancellationToken ct)
    {
        var interruption = new DeploymentInterruption
        {
            ServerTaskId = request.ServerTaskId,
            DeploymentId = request.DeploymentId,
            InterruptionType = request.InterruptionType,
            StepDisplayOrder = request.StepDisplayOrder,
            StepName = request.StepName,
            ActionName = request.ActionName,
            MachineName = request.MachineName,
            ErrorMessage = request.ErrorMessage,
            FormJson = request.Form != null ? JsonSerializer.Serialize(request.Form) : null,
            SpaceId = request.SpaceId,
            ResponsibleTeamIds = request.ResponsibleTeamIds
        };

        await repository.InsertAsync(interruption, ct).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);

        await serverTaskService.SetHasPendingInterruptionsAsync(request.ServerTaskId, true, ct).ConfigureAwait(false);

        return interruption;
    }

    public async Task SubmitInterruptionAsync(int interruptionId, Dictionary<string, string> values, CancellationToken ct = default)
    {
        var interruption = await repository.GetByIdAsync<DeploymentInterruption>(interruptionId, ct).ConfigureAwait(false);

        if (interruption == null)
            throw new InterruptionNotFoundException(interruptionId);

        await EnsureTaskNotImportedAsync(interruption, ct).ConfigureAwait(false);

        var access = currentUser.Id.HasValue ? await authService.EnsureCanActAsync(interruption, currentUser.Id.Value, ct).ConfigureAwait(false) : (InterruptionAccess?)null;

        RecordAdministratorOverride(interruption, access, currentUser.Id, currentUser.Name);

        var outcome = InterruptionFormBuilder.ResolveOutcome(interruption.InterruptionType, values);

        interruption.SubmittedValuesJson = JsonSerializer.Serialize(values);
        interruption.Resolution = outcome.ToString();
        interruption.ResolvedAt = DateTimeOffset.UtcNow;

        await repository.UpdateAsync(interruption, ct).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);

        var remaining = await GetPendingInterruptionsAsync(interruption.ServerTaskId, ct).ConfigureAwait(false);

        if (remaining.Count == 0)
            await serverTaskService.SetHasPendingInterruptionsAsync(interruption.ServerTaskId, false, ct).ConfigureAwait(false);

        live?.Changed(LiveTopic.ServerTask(interruption.ServerTaskId));
    }

    public async Task TakeResponsibilityAsync(int interruptionId, string userId, CancellationToken ct = default)
    {
        var interruption = await repository.GetByIdAsync<DeploymentInterruption>(interruptionId, ct).ConfigureAwait(false);

        if (interruption == null)
            throw new InterruptionNotFoundException(interruptionId);

        await EnsureTaskNotImportedAsync(interruption, ct).ConfigureAwait(false);

        if (int.TryParse(userId, out var uid))
        {
            var access = await authService.EnsureCanActAsync(interruption, uid, ct).ConfigureAwait(false);
            LogResponsibilityOverride(interruption, access, uid);
        }

        interruption.ResponsibleUserId = userId;

        await repository.UpdateAsync(interruption, ct).ConfigureAwait(false);
        await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);

        live?.Changed(LiveTopic.ServerTask(interruption.ServerTaskId));
    }

    // An imported Octopus interruption is a resolved historical record; answering or claiming it would rewrite history.
    private async Task EnsureTaskNotImportedAsync(DeploymentInterruption interruption, CancellationToken ct)
    {
        if (await serverTaskService.IsImportedAsync(interruption.ServerTaskId, ct).ConfigureAwait(false))
            throw new ImportedServerTaskReadOnlyException(interruption.ServerTaskId);
    }

    // Every submission replaces the resolution, so it also replaces the audit fields: a later non-override
    // decision must not inherit an earlier administrator's name.
    private static void RecordAdministratorOverride(DeploymentInterruption interruption, InterruptionAccess? access, int? userId, string userName)
    {
        var isOverride = access == InterruptionAccess.AdministratorOverride;

        interruption.AdministratorOverrideUserId = isOverride ? userId : null;
        interruption.AdministratorOverrideUserName = isOverride ? userName : null;

        if (!isOverride) return;

        Log.Warning("Interruption {InterruptionId} of task {ServerTaskId} ({StepName}) was resolved by user {UserId} via administrator override of responsible teams {ResponsibleTeamIds}", interruption.Id, interruption.ServerTaskId, interruption.StepName, userId, interruption.ResponsibleTeamIds);
    }

    private static void LogResponsibilityOverride(DeploymentInterruption interruption, InterruptionAccess access, int userId)
    {
        if (access != InterruptionAccess.AdministratorOverride) return;

        Log.Warning("User {UserId} took responsibility for interruption {InterruptionId} of task {ServerTaskId} via administrator override of responsible teams {ResponsibleTeamIds}", userId, interruption.Id, interruption.ServerTaskId, interruption.ResponsibleTeamIds);
    }

    public async Task<InterruptionOutcome> WaitForInterruptionAsync(int interruptionId, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var interruption = await repository.QueryNoTracking<DeploymentInterruption>(i => i.Id == interruptionId).FirstOrDefaultAsync(ct).ConfigureAwait(false);

            if (interruption?.Resolution != null && Enum.TryParse<InterruptionOutcome>(interruption.Resolution, true, out var outcome))
                return outcome;

            await Task.Delay(PollIntervalMs, ct).ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();

        return InterruptionOutcome.Abort;
    }

    public async Task<DeploymentInterruption> GetInterruptionByIdAsync(int interruptionId, CancellationToken ct = default)
    {
        return await repository.GetByIdAsync<DeploymentInterruption>(interruptionId, ct).ConfigureAwait(false);
    }

    public async Task<List<DeploymentInterruption>> GetPendingInterruptionsAsync(int serverTaskId, CancellationToken ct = default)
    {
        return await repository.ToListAsync(PendingOf(serverTaskId), ct).ConfigureAwait(false);
    }

    public async Task<PagedResult<InterruptionDto>> ListPendingInterruptionsAsync(ListTaskInterruptionsRequest request, CancellationToken ct = default)
    {
        var spaceId = request.SpaceId!.Value;
        var query = repository.QueryNoTracking(PendingOf(request.TaskId)).Where(i => i.SpaceId == spaceId);

        var totalCount = await query.CountAsync(ct).ConfigureAwait(false);
        var page = await query.OrderBy(i => i.Id).Skip(request.Skip).Take(request.Take).ToListAsync(ct).ConfigureAwait(false);

        var access = await authService.GetAccessForEachAsync(page, currentUser.Id, ct).ConfigureAwait(false);
        var teamNames = await TeamNamesOfAsync(page, ct).ConfigureAwait(false);

        return new PagedResult<InterruptionDto> { Items = page.Select((interruption, i) => WithResponsibleTeams(InterruptionDtoMapper.ToDto(interruption, access[i]), interruption, teamNames)).ToList(), TotalCount = totalCount };
    }

    // Who may answer: the responsible teams by name, read once for the page.
    private async Task<IReadOnlyDictionary<int, string>> TeamNamesOfAsync(IReadOnlyCollection<DeploymentInterruption> page, CancellationToken ct)
    {
        var ids = page.SelectMany(i => TeamIdParser.ParseCsv(i.ResponsibleTeamIds)).Distinct().ToList();

        if (ids.Count == 0) return new Dictionary<int, string>();

        return (await teams.GetByIdsAsync(ids, ct).ConfigureAwait(false)).ToDictionary(t => t.Id, t => t.Name);
    }

    private static InterruptionDto WithResponsibleTeams(InterruptionDto dto, DeploymentInterruption interruption, IReadOnlyDictionary<int, string> teamNames)
    {
        dto.ResponsibleTeams = InterruptionDtoMapper.ResponsibleTeamsOf(interruption, teamNames);

        return dto;
    }

    // What every pending-interruption read shares; a list adds only its own space, ordering and paging.
    private static Expression<Func<DeploymentInterruption, bool>> PendingOf(int serverTaskId) => i => i.ServerTaskId == serverTaskId && i.Resolution == null;

    public Task<DeploymentInterruption> FindResolvedInterruptionAsync(int serverTaskId, string stepName, string actionName, string machineName, CancellationToken ct = default)
        => _dbGate.RunAsync(() => repository.QueryNoTracking<DeploymentInterruption>(i =>
                i.ServerTaskId == serverTaskId && i.StepName == stepName && i.ActionName == actionName && i.MachineName == machineName && i.Resolution != null)
            .OrderByDescending(i => i.CreatedDate)
            .FirstOrDefaultAsync(ct), ct);

    public async Task CancelPendingInterruptionsAsync(int serverTaskId, CancellationToken ct = default)
    {
        var pending = await GetPendingInterruptionsAsync(serverTaskId, ct).ConfigureAwait(false);

        foreach (var interruption in pending)
        {
            interruption.Resolution = InterruptionOutcome.Abort.ToString();
            interruption.ResolvedAt = DateTimeOffset.UtcNow;
            await repository.UpdateAsync(interruption, ct).ConfigureAwait(false);
        }

        if (pending.Count > 0)
        {
            await unitOfWork.SaveChangesAsync(ct).ConfigureAwait(false);
            await serverTaskService.SetHasPendingInterruptionsAsync(serverTaskId, false, ct).ConfigureAwait(false);
        }
    }
}
