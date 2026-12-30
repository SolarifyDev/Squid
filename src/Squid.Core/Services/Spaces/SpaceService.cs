using AutoMapper;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Assistant.Conversations;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Common;
using Squid.Core.Services.Deployments.Runbooks;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Spaces.Exceptions;
using Squid.Core.Services.Teams;
using Squid.Message.Commands.Spaces;
using Squid.Message.Models.Spaces;
using Squid.Message.Requests;
using Squid.Message.Response;

namespace Squid.Core.Services.Spaces;

public interface ISpaceService : IScopedDependency
{
    Task<SpaceDto> CreateAsync(CreateSpaceCommand command, CancellationToken ct = default);
    Task<SpaceDto> UpdateAsync(UpdateSpaceCommand command, CancellationToken ct = default);
    Task DeleteAsync(int id, CancellationToken ct = default);
    Task<SpaceDto> GetByIdAsync(int id, CancellationToken ct = default);
    Task<List<SpaceDto>> GetAllAsync(CancellationToken ct = default);
    Task<PagedResult<SpaceDto>> ListAsync(PagedRequest page, CancellationToken ct = default);
    Task<SpaceManagersDto> GetManagersAsync(int spaceId, CancellationToken ct = default);
}

public class SpaceService(
    IMapper mapper,
    ISpaceDataProvider spaceDataProvider,
    IRepository repository,
    ITeamDataProvider teamDataProvider,
    IScopedUserRoleDataProvider scopedUserRoleDataProvider,
    IUserRoleDataProvider userRoleDataProvider,
    IRoleGivingGuard roleGiving,
    IRoleGivingTransaction roleGivingTransaction,
    IBuiltInFeedProvisioner builtInFeeds,
    IDefaultMachinePolicyProvisioner defaultMachinePolicies,
    IAssistantConversationStore assistantConversations,
    IRunbookAggregateDataProvider runbookAggregateDataProvider = null,
    IGenericDataProvider genericDataProvider = null) : ISpaceService
{
    private const string SpaceOwnerRoleName = "Space Owner";

    public async Task<SpaceDto> CreateAsync(CreateSpaceCommand command, CancellationToken ct = default)
    {
        var space = mapper.Map<Persistence.Entities.Deployments.Space>(command);

        await spaceDataProvider.AddAsync(space, ct: ct).ConfigureAwait(false);
        await AssignOwnerTeamsAsync(space.Id, command.OwnerTeamIds, ct).ConfigureAwait(false);
        await SyncOwnerUsersAsync(space, command.OwnerUserIds, ct).ConfigureAwait(false);
        await builtInFeeds.EnsureAsync(space.Id, ct).ConfigureAwait(false);
        await defaultMachinePolicies.EnsureAsync(space.Id, ct).ConfigureAwait(false);

        return mapper.Map<SpaceDto>(space);
    }

    public Task<SpaceDto> UpdateAsync(UpdateSpaceCommand command, CancellationToken ct = default) => roleGivingTransaction.RunAsync(() => ChangeAsync(command, ct), ct);

    private async Task<SpaceDto> ChangeAsync(UpdateSpaceCommand command, CancellationToken ct)
    {
        var space = await spaceDataProvider.GetByIdAsync(command.Id, ct).ConfigureAwait(false);

        if (space == null)
            throw new SpaceNotFoundException(command.Id);

        await EnsureMayAddOwnersAsync(space, command, ct).ConfigureAwait(false);

        if (command.DefaultRunbookRunRetentionPolicy is { } policy)
        {
            RunbookRetentionService.EnsureValid(policy, nameof(command.DefaultRunbookRunRetentionPolicy));
            space.DefaultRunbookRunRetentionPolicy = policy;
        }

        mapper.Map(command, space);

        await spaceDataProvider.UpdateAsync(space, ct: ct).ConfigureAwait(false);
        await SyncOwnerTeamsAsync(space.Id, command.OwnerTeamIds, ct).ConfigureAwait(false);
        await SyncOwnerUsersAsync(space, command.OwnerUserIds, ct).ConfigureAwait(false);

        return mapper.Map<SpaceDto>(space);
    }

    public async Task DeleteAsync(int id, CancellationToken ct = default)
    {
        async Task DeleteSpaceCoreAsync(CancellationToken token)
        {
            var isRelational = repository.Database != null && repository.Database.IsRelational();

            if (isRelational)
            {
                await repository.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT id FROM space WHERE id = {id} FOR UPDATE",
                    token).ConfigureAwait(false);
            }

            var space = await spaceDataProvider.GetByIdAsync(id, token).ConfigureAwait(false);

            if (space == null)
                throw new SpaceNotFoundException(id);

            if (space.IsDefault)
                throw new DefaultSpaceDeletionException();

            if (runbookAggregateDataProvider != null)
            {
                if (isRelational)
                {
                    await repository.Database.ExecuteSqlInterpolatedAsync(
                        $"SELECT id FROM runbook WHERE space_id = {space.Id} ORDER BY id FOR UPDATE",
                        token).ConfigureAwait(false);
                }

                var hasActiveRun = await (
                    from run in repository.QueryNoTracking<RunbookRun>(r => r.SpaceId == space.Id)
                    join task in repository.QueryNoTracking<Persistence.Entities.Deployments.ServerTask>()
                        on run.ServerTaskId equals task.Id
                    where TaskState.NonTerminalStates.Contains(task.State)
                    select run.Id).AnyAsync(token).ConfigureAwait(false);

                if (hasActiveRun)
                {
                    throw new RunbookConflictException(
                        "runbook.active_run_exists",
                        "Cannot delete a space while one of its Runbooks has an active run.");
                }

                var ownedRunbooks = await repository.QueryNoTracking<Runbook>(r => r.SpaceId == space.Id)
                    .OrderBy(r => r.Id)
                    .Select(r => new { r.Id, r.ProjectId, r.SpaceId })
                    .ToListAsync(token).ConfigureAwait(false);

                foreach (var runbook in ownedRunbooks)
                {
                    await runbookAggregateDataProvider
                        .DeleteAsync(runbook.Id, runbook.ProjectId, runbook.SpaceId, token)
                        .ConfigureAwait(false);
                }
            }

            if (isRelational)
            {
                await repository.Database.ExecuteSqlInterpolatedAsync(
                    $"DELETE FROM project_trigger WHERE space_id = {space.Id}",
                    token).ConfigureAwait(false);
            }

            await CleanupSpaceManagersAsync(space, token).ConfigureAwait(false);

            await spaceDataProvider.DeleteWithAsync(
                space,
                (transaction, innerToken) => assistantConversations.DeleteBySpaceAsync(id, transaction, innerToken),
                token).ConfigureAwait(false);
        }

        if (genericDataProvider != null)
            await genericDataProvider.ExecuteInTransactionAsync(DeleteSpaceCoreAsync, ct).ConfigureAwait(false);
        else
            await DeleteSpaceCoreAsync(ct).ConfigureAwait(false);
    }

    public async Task<SpaceDto> GetByIdAsync(int id, CancellationToken ct = default)
    {
        var space = await spaceDataProvider.GetByIdAsync(id, ct).ConfigureAwait(false);

        if (space == null)
            throw new SpaceNotFoundException(id);

        return mapper.Map<SpaceDto>(space);
    }

    public async Task<List<SpaceDto>> GetAllAsync(CancellationToken ct = default)
    {
        var spaces = await spaceDataProvider.GetAllAsync(ct).ConfigureAwait(false);

        return mapper.Map<List<SpaceDto>>(spaces);
    }

    public async Task<PagedResult<SpaceDto>> ListAsync(PagedRequest page, CancellationToken ct = default)
    {
        var spaces = await spaceDataProvider.GetPageAsync(page.Skip, page.Take, ct).ConfigureAwait(false);

        return new PagedResult<SpaceDto> { Items = mapper.Map<List<SpaceDto>>(spaces.Items), TotalCount = spaces.TotalCount };
    }

    public async Task<SpaceManagersDto> GetManagersAsync(int spaceId, CancellationToken ct = default)
    {
        var space = await spaceDataProvider.GetByIdAsync(spaceId, ct).ConfigureAwait(false);

        if (space == null)
            throw new SpaceNotFoundException(spaceId);

        var spaceOwnerRoleId = await ResolveSpaceOwnerRoleIdAsync(ct).ConfigureAwait(false);

        var teams = await repository.QueryNoTracking<ScopedUserRole>()
            .Where(sr => sr.SpaceId == spaceId && sr.UserRoleId == spaceOwnerRoleId)
            .Join(repository.QueryNoTracking<Team>(), sr => sr.TeamId, t => (int?)t.Id, (sr, t) => new SpaceManagerTeamDto { TeamId = t.Id, TeamName = t.Name })
            .ToListAsync(ct).ConfigureAwait(false);

        var result = new SpaceManagersDto();

        if (space.OwnerTeamId != null)
        {
            teams.RemoveAll(t => t.TeamId == space.OwnerTeamId.Value);

            var members = await teamDataProvider.GetMembersByTeamIdAsync(space.OwnerTeamId.Value, ct).ConfigureAwait(false);
            var userIds = members.Select(m => m.UserId).ToList();

            if (userIds.Count > 0)
            {
                result.Users = await repository.QueryNoTracking<UserAccount>(u => userIds.Contains(u.Id))
                    .Select(u => new SpaceManagerUserDto { UserId = u.Id, UserName = u.UserName, DisplayName = u.DisplayName })
                    .ToListAsync(ct).ConfigureAwait(false);
            }
        }

        result.Teams = teams;

        return result;
    }

    // Only when owners are added. A space that is being created holds nothing yet, so whoever may create it chooses its owners.
    private async Task EnsureMayAddOwnersAsync(Persistence.Entities.Deployments.Space space, UpdateSpaceCommand command, CancellationToken ct)
    {
        var ownerRole = await ResolveSpaceOwnerRoleAsync(ct).ConfigureAwait(false);
        var ownerTeamIds = (await OwnerAssignmentsAsync(space.Id, ownerRole.Id, space.OwnerTeamId, ct).ConfigureAwait(false)).Select(r => r.TeamId.Value);
        var ownerUserIds = space.OwnerTeamId is { } teamId ? (await teamDataProvider.GetMembersByTeamIdAsync(teamId, ct).ConfigureAwait(false) ?? []).Select(m => m.UserId) : [];
        var addsUsers = command.OwnerUserIds.Except(ownerUserIds).Any();

        if (command.OwnerTeamIds.Except(ownerTeamIds).Any() || (addsUsers && space.OwnerTeamId == null)) await roleGiving.EnsureMayGiveAsync(ownerRole, space.Id, null, ct).ConfigureAwait(false);
        if (addsUsers && space.OwnerTeamId != null) await roleGiving.EnsureMayAddMemberAsync(space.OwnerTeamId.Value, ct).ConfigureAwait(false);
    }

    // The teams that own the space, besides the one that holds its single owners.
    private async Task<List<ScopedUserRole>> OwnerAssignmentsAsync(int spaceId, int spaceOwnerRoleId, int? autoTeamId, CancellationToken ct)
    {
        var assignments = await repository.QueryNoTracking<ScopedUserRole>()
            .Where(sr => sr.SpaceId == spaceId && sr.UserRoleId == spaceOwnerRoleId && sr.TeamId != null)
            .ToListAsync(ct).ConfigureAwait(false);

        return assignments.Where(sr => sr.TeamId != autoTeamId).ToList();
    }

    private async Task<int> ResolveSpaceOwnerRoleIdAsync(CancellationToken ct) => (await ResolveSpaceOwnerRoleAsync(ct).ConfigureAwait(false)).Id;

    private async Task<UserRole> ResolveSpaceOwnerRoleAsync(CancellationToken ct)
    {
        var role = await userRoleDataProvider.GetByNameAsync(SpaceOwnerRoleName, ct).ConfigureAwait(false);

        if (role == null)
            throw new InvalidOperationException($"Built-in role '{SpaceOwnerRoleName}' not found");

        return role;
    }

    private async Task AssignOwnerTeamsAsync(int spaceId, List<int> teamIds, CancellationToken ct)
    {
        if (teamIds.Count == 0) return;

        var spaceOwnerRoleId = await ResolveSpaceOwnerRoleIdAsync(ct).ConfigureAwait(false);

        foreach (var teamId in teamIds)
        {
            var scopedRole = new ScopedUserRole { TeamId = teamId, UserRoleId = spaceOwnerRoleId, SpaceId = spaceId };

            await scopedUserRoleDataProvider.AddAsync(scopedRole, ct: ct).ConfigureAwait(false);
        }
    }

    private async Task SyncOwnerTeamsAsync(int spaceId, List<int> newTeamIds, CancellationToken ct)
    {
        var spaceOwnerRoleId = await ResolveSpaceOwnerRoleIdAsync(ct).ConfigureAwait(false);

        var space = await spaceDataProvider.GetByIdAsync(spaceId, ct).ConfigureAwait(false);
        var currentScopedRoles = await OwnerAssignmentsAsync(spaceId, spaceOwnerRoleId, space?.OwnerTeamId, ct).ConfigureAwait(false);
        var currentTeamIds = currentScopedRoles.Select(sr => sr.TeamId.Value).ToHashSet();
        var newTeamIdSet = newTeamIds.ToHashSet();

        var toAdd = newTeamIdSet.Except(currentTeamIds).ToList();
        var toRemove = currentScopedRoles.Where(sr => !newTeamIdSet.Contains(sr.TeamId.Value)).ToList();

        foreach (var scopedRole in toRemove)
        {
            await scopedUserRoleDataProvider.DeleteAsync(scopedRole.Id, ct).ConfigureAwait(false);
        }

        foreach (var teamId in toAdd)
        {
            var scopedRole = new ScopedUserRole { TeamId = teamId, UserRoleId = spaceOwnerRoleId, SpaceId = spaceId };

            await scopedUserRoleDataProvider.AddAsync(scopedRole, ct: ct).ConfigureAwait(false);
        }
    }

    private async Task SyncOwnerUsersAsync(Persistence.Entities.Deployments.Space space, List<int> newUserIds, CancellationToken ct)
    {
        if (newUserIds.Count == 0 && space.OwnerTeamId == null) return;

        if (newUserIds.Count == 0 && space.OwnerTeamId != null)
        {
            await DeleteAutoTeamAsync(space, ct).ConfigureAwait(false);
            return;
        }

        if (space.OwnerTeamId == null)
        {
            await CreateAutoTeamAsync(space, ct).ConfigureAwait(false);
        }

        var currentMembers = await teamDataProvider.GetMembersByTeamIdAsync(space.OwnerTeamId!.Value, ct).ConfigureAwait(false) ?? new();
        var currentUserIds = currentMembers.Select(m => m.UserId).ToHashSet();
        var newUserIdSet = newUserIds.ToHashSet();

        var toAdd = newUserIdSet.Except(currentUserIds).ToList();
        var toRemove = currentMembers.Where(m => !newUserIdSet.Contains(m.UserId)).ToList();

        foreach (var member in toRemove)
        {
            await teamDataProvider.RemoveMemberAsync(member, ct: ct).ConfigureAwait(false);
        }

        foreach (var userId in toAdd)
        {
            var member = new TeamMember { TeamId = space.OwnerTeamId!.Value, UserId = userId };

            await teamDataProvider.AddMemberAsync(member, ct: ct).ConfigureAwait(false);
        }
    }

    private async Task CreateAutoTeamAsync(Persistence.Entities.Deployments.Space space, CancellationToken ct)
    {
        var team = new Team { Name = $"Space Owners ({space.Name})", SpaceId = 0, IsBuiltIn = true };

        await teamDataProvider.AddAsync(team, ct: ct).ConfigureAwait(false);

        var spaceOwnerRoleId = await ResolveSpaceOwnerRoleIdAsync(ct).ConfigureAwait(false);
        var scopedRole = new ScopedUserRole { TeamId = team.Id, UserRoleId = spaceOwnerRoleId, SpaceId = space.Id };

        await scopedUserRoleDataProvider.AddAsync(scopedRole, ct: ct).ConfigureAwait(false);

        space.OwnerTeamId = team.Id;

        await spaceDataProvider.UpdateAsync(space, ct: ct).ConfigureAwait(false);
    }

    private async Task DeleteAutoTeamAsync(Persistence.Entities.Deployments.Space space, CancellationToken ct)
    {
        var autoTeamId = space.OwnerTeamId!.Value;

        var members = await teamDataProvider.GetMembersByTeamIdAsync(autoTeamId, ct).ConfigureAwait(false);

        foreach (var member in members)
        {
            await teamDataProvider.RemoveMemberAsync(member, ct: ct).ConfigureAwait(false);
        }

        var scopedRoles = await repository.QueryNoTracking<ScopedUserRole>()
            .Where(sr => sr.TeamId == autoTeamId)
            .ToListAsync(ct).ConfigureAwait(false);

        var scopedRoleIds = scopedRoles.Select(sr => sr.Id).ToList();

        if (scopedRoleIds.Count > 0)
        {
            await repository.ExecuteDeleteAsync<ScopedUserRoleProject>(x => scopedRoleIds.Contains(x.ScopedUserRoleId), ct).ConfigureAwait(false);
            await repository.ExecuteDeleteAsync<ScopedUserRoleEnvironment>(x => scopedRoleIds.Contains(x.ScopedUserRoleId), ct).ConfigureAwait(false);
            await repository.ExecuteDeleteAsync<ScopedUserRoleProjectGroup>(x => scopedRoleIds.Contains(x.ScopedUserRoleId), ct).ConfigureAwait(false);
        }

        foreach (var scopedRole in scopedRoles)
        {
            await scopedUserRoleDataProvider.DeleteAsync(scopedRole.Id, ct).ConfigureAwait(false);
        }

        var team = await teamDataProvider.GetByIdAsync(autoTeamId, ct).ConfigureAwait(false);

        if (team != null)
            await teamDataProvider.DeleteAsync(team, ct: ct).ConfigureAwait(false);

        space.OwnerTeamId = null;

        await spaceDataProvider.UpdateAsync(space, ct: ct).ConfigureAwait(false);
    }

    private async Task CleanupSpaceManagersAsync(Persistence.Entities.Deployments.Space space, CancellationToken ct)
    {
        await CleanupScopedRoleChildrenAsync(space.Id, ct).ConfigureAwait(false);
        await repository.ExecuteDeleteAsync<ScopedUserRole>(x => x.SpaceId == space.Id, ct).ConfigureAwait(false);
        await CleanupSpaceScopedTeamsAsync(space, ct).ConfigureAwait(false);
    }

    private async Task CleanupScopedRoleChildrenAsync(int spaceId, CancellationToken ct)
    {
        var scopedRoleIds = await repository.QueryNoTracking<ScopedUserRole>(x => x.SpaceId == spaceId)
            .Select(x => x.Id).ToListAsync(ct).ConfigureAwait(false);

        if (scopedRoleIds.Count == 0) return;

        await repository.ExecuteDeleteAsync<ScopedUserRoleProject>(x => scopedRoleIds.Contains(x.ScopedUserRoleId), ct).ConfigureAwait(false);
        await repository.ExecuteDeleteAsync<ScopedUserRoleEnvironment>(x => scopedRoleIds.Contains(x.ScopedUserRoleId), ct).ConfigureAwait(false);
        await repository.ExecuteDeleteAsync<ScopedUserRoleProjectGroup>(x => scopedRoleIds.Contains(x.ScopedUserRoleId), ct).ConfigureAwait(false);
    }

    private async Task CleanupSpaceScopedTeamsAsync(Persistence.Entities.Deployments.Space space, CancellationToken ct)
    {
        var spaceScopedTeams = await repository.QueryNoTracking<Team>(x => x.SpaceId == space.Id)
            .ToListAsync(ct).ConfigureAwait(false);

        foreach (var team in spaceScopedTeams)
        {
            await teamDataProvider.DeleteMembersByTeamIdAsync(team.Id, ct).ConfigureAwait(false);
            await teamDataProvider.DeleteAsync(team, ct: ct).ConfigureAwait(false);
        }

        if (space.OwnerTeamId != null)
        {
            var ownerAlreadyDeleted = spaceScopedTeams.Any(t => t.Id == space.OwnerTeamId.Value);

            if (!ownerAlreadyDeleted)
            {
                await teamDataProvider.DeleteMembersByTeamIdAsync(space.OwnerTeamId.Value, ct).ConfigureAwait(false);

                var autoTeam = await teamDataProvider.GetByIdAsync(space.OwnerTeamId.Value, ct).ConfigureAwait(false);

                if (autoTeam != null)
                    await teamDataProvider.DeleteAsync(autoTeam, ct: ct).ConfigureAwait(false);
            }
        }
    }
}
