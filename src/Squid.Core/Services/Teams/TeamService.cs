using AutoMapper;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Teams.Exceptions;
using Squid.Message.Commands.Teams;
using Squid.Message.Models.Teams;
using Squid.Message.Requests;
using Squid.Message.Response;

namespace Squid.Core.Services.Teams;

public interface ITeamService : IScopedDependency
{
    Task<TeamDto> CreateAsync(CreateTeamCommand command, CancellationToken ct = default);
    Task<TeamDto> UpdateAsync(UpdateTeamCommand command, CancellationToken ct = default);
    Task DeleteAsync(int id, CancellationToken ct = default);
    Task<TeamDto> GetByIdAsync(int id, CancellationToken ct = default);
    Task<List<TeamDto>> GetAllBySpaceAsync(int spaceId, CancellationToken ct = default);
    Task<PagedResult<TeamDto>> ListAsync(int spaceId, PagedRequest page, CancellationToken ct = default);
    Task AddMemberAsync(int teamId, int userId, CancellationToken ct = default);
    Task RemoveMemberAsync(int teamId, int userId, CancellationToken ct = default);
    Task<List<TeamMemberDto>> GetMembersAsync(int teamId, CancellationToken ct = default);
    /// <summary>One page of an existing team's members, in user id order; throws <see cref="TeamNotFoundException"/> for a team that does not exist.</summary>
    Task<PagedResult<TeamMemberDto>> ListMembersAsync(int teamId, PagedRequest page, CancellationToken ct = default);
}

public class TeamService(IMapper mapper, ITeamDataProvider teamDataProvider, IRepository repository, IScopedUserRoleDataProvider scopedUserRoleDataProvider, IRoleGivingGuard roleGiving, IRoleGivingTransaction roleGivingTransaction) : ITeamService
{
    public async Task<TeamDto> CreateAsync(CreateTeamCommand command, CancellationToken ct = default)
    {
        var team = mapper.Map<Team>(command);

        await teamDataProvider.AddAsync(team, ct: ct).ConfigureAwait(false);

        return mapper.Map<TeamDto>(team);
    }

    public async Task<TeamDto> UpdateAsync(UpdateTeamCommand command, CancellationToken ct = default)
    {
        var team = await teamDataProvider.GetByIdAsync(command.Id, ct).ConfigureAwait(false);

        if (team == null)
            throw new TeamNotFoundException(command.Id);

        if (team.IsBuiltIn)
            throw new BuiltInTeamChangeException(BuiltInTeamChangeException.Modify);

        mapper.Map(command, team);

        await teamDataProvider.UpdateAsync(team, ct: ct).ConfigureAwait(false);

        return mapper.Map<TeamDto>(team);
    }

    public async Task DeleteAsync(int id, CancellationToken ct = default)
    {
        var team = await teamDataProvider.GetByIdAsync(id, ct).ConfigureAwait(false);

        if (team == null)
            throw new TeamNotFoundException(id);

        if (team.IsBuiltIn)
            throw new BuiltInTeamChangeException(BuiltInTeamChangeException.Delete);

        await CascadeDeleteTeamDependenciesAsync(id, ct).ConfigureAwait(false);
        await teamDataProvider.DeleteAsync(team, ct: ct).ConfigureAwait(false);
    }

    private async Task CascadeDeleteTeamDependenciesAsync(int teamId, CancellationToken ct)
    {
        var scopedRoles = await scopedUserRoleDataProvider.GetByTeamIdsAsync(new List<int> { teamId }, ct).ConfigureAwait(false);
        var scopedRoleIds = scopedRoles.Select(sr => sr.Id).ToList();

        if (scopedRoleIds.Count > 0)
        {
            await repository.ExecuteDeleteAsync<ScopedUserRoleProject>(x => scopedRoleIds.Contains(x.ScopedUserRoleId), ct).ConfigureAwait(false);
            await repository.ExecuteDeleteAsync<ScopedUserRoleEnvironment>(x => scopedRoleIds.Contains(x.ScopedUserRoleId), ct).ConfigureAwait(false);
            await repository.ExecuteDeleteAsync<ScopedUserRoleProjectGroup>(x => scopedRoleIds.Contains(x.ScopedUserRoleId), ct).ConfigureAwait(false);
        }

        await repository.ExecuteDeleteAsync<ScopedUserRole>(x => x.TeamId == teamId, ct).ConfigureAwait(false);
        await teamDataProvider.DeleteMembersByTeamIdAsync(teamId, ct).ConfigureAwait(false);
    }

    public async Task<TeamDto> GetByIdAsync(int id, CancellationToken ct = default)
    {
        var team = await teamDataProvider.GetByIdAsync(id, ct).ConfigureAwait(false);

        if (team == null)
            throw new TeamNotFoundException(id);

        return mapper.Map<TeamDto>(team);
    }

    public async Task<List<TeamDto>> GetAllBySpaceAsync(int spaceId, CancellationToken ct = default)
    {
        var teams = await teamDataProvider.GetAllBySpaceAsync(spaceId, ct).ConfigureAwait(false);

        return mapper.Map<List<TeamDto>>(teams);
    }

    public async Task<PagedResult<TeamDto>> ListAsync(int spaceId, PagedRequest page, CancellationToken ct = default)
    {
        var teams = await teamDataProvider.GetPageBySpaceAsync(spaceId, page.Skip, page.Take, ct).ConfigureAwait(false);

        return new PagedResult<TeamDto> { Items = mapper.Map<List<TeamDto>>(teams.Items), TotalCount = teams.TotalCount };
    }

    public Task AddMemberAsync(int teamId, int userId, CancellationToken ct = default) => roleGivingTransaction.RunAsync(() => JoinAsync(new TeamMember { TeamId = teamId, UserId = userId }, ct), ct);

    private async Task<TeamMember> JoinAsync(TeamMember member, CancellationToken ct)
    {
        var team = await teamDataProvider.GetByIdAsync(member.TeamId, ct).ConfigureAwait(false);

        if (team == null)
            throw new TeamNotFoundException(member.TeamId);

        if (team.IsBuiltIn && team.Name == "Everyone")
            throw new EveryoneTeamMembershipException(EveryoneTeamMembershipException.Add);

        await roleGiving.EnsureMayAddMemberAsync(member.TeamId, ct).ConfigureAwait(false);

        await teamDataProvider.AddMemberAsync(member, ct: ct).ConfigureAwait(false);

        return member;
    }

    public async Task RemoveMemberAsync(int teamId, int userId, CancellationToken ct = default)
    {
        var team = await teamDataProvider.GetByIdAsync(teamId, ct).ConfigureAwait(false);

        if (team == null)
            throw new TeamNotFoundException(teamId);

        if (team.IsBuiltIn && team.Name == "Everyone")
            throw new EveryoneTeamMembershipException(EveryoneTeamMembershipException.Remove);

        await teamDataProvider.RemoveMemberAsync(new TeamMember { TeamId = teamId, UserId = userId }, ct: ct).ConfigureAwait(false);
    }

    public async Task<List<TeamMemberDto>> GetMembersAsync(int teamId, CancellationToken ct = default)
    {
        var members = await MembersOf(teamId).ToListAsync(ct).ConfigureAwait(false);

        return members;
    }

    public async Task<PagedResult<TeamMemberDto>> ListMembersAsync(int teamId, PagedRequest page, CancellationToken ct = default)
    {
        if (await teamDataProvider.GetByIdAsync(teamId, ct).ConfigureAwait(false) == null)
            throw new TeamNotFoundException(teamId);

        var members = MembersOf(teamId);

        var totalCount = await members.CountAsync(ct).ConfigureAwait(false);
        var items = await members.OrderBy(m => m.UserId).Skip(page.Skip).Take(page.Take).ToListAsync(ct).ConfigureAwait(false);

        return new PagedResult<TeamMemberDto> { Items = items, TotalCount = totalCount };
    }

    // A team's members with their names: the one query both member lists read.
    private IQueryable<TeamMemberDto> MembersOf(int teamId) => repository.QueryNoTracking<TeamMember>(m => m.TeamId == teamId).Join(repository.QueryNoTracking<UserAccount>(), m => m.UserId, u => u.Id, (m, u) => new TeamMemberDto { TeamId = m.TeamId, UserId = m.UserId, UserName = u.UserName, DisplayName = u.DisplayName });
}
