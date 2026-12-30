using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Teams;
using Squid.Message.Requests.Deployments.Channel;
using Squid.Message.Requests.Deployments.Environment;
using Squid.Message.Requests.Deployments.Project;
using Squid.Message.Requests.Deployments.ProjectGroup;
using Squid.Message.Requests.Deployments.Release;
using Squid.Message.Requests.Deployments.ServerTask;
using Squid.Message.Requests.Deployments.Variable;
using Squid.Message.Requests.Events;
using Squid.Message.Requests.Machines;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>
/// What a team member holding each built-in role could do and see, for every kind of scope, as recorded on the version before grants to people and
/// the per-project access setting existed. Lists are read first, then single reads, then changes, so an allowed delete does not blunt the rest.
/// </summary>
public partial class RoleScopeEnforcementIntegrationTests
{
    private const int BuiltInRoleHolder = 7900;

    public enum HeldAt { System, Space, Group, Project, Environment, ProjectInEnvironment }

    public static TheoryData<string, HeldAt> BuiltInRoleMatrix()
    {
        var data = new TheoryData<string, HeldAt>();

        // Project Owner and Project Publisher came with project access.
        foreach (var role in BuiltInRoles.All.Where(role => role != BuiltInRoles.ProjectOwner && role != BuiltInRoles.ProjectPublisher))
        foreach (var at in Enum.GetValues<HeldAt>())
            data.Add(role.Name, at);

        return data;
    }

    [Theory]
    [MemberData(nameof(BuiltInRoleMatrix))]
    public async Task BuiltInRole_KeepsExactlyTheAccessItHadBeforeProjectAccessExisted(string roleName, HeldAt at)
    {
        var w = await SeedAsync();
        await GrantBuiltInRoleAsync(roleName, at, w);

        var lists = await ListsAsync(w);
        var actual = $"{await ActionsAsync()} {lists}";

        actual.ShouldBe(AccessBeforeProjectAccess[$"{roleName}/{at}"], customMessage: $"{roleName} held at {at}: a letter per action of Cases (reads first), then what each list shows");

        async Task<string> ActionsAsync()
        {
            var answers = new List<char>();

            foreach (var (_, send) in Cases.Where(c => IsRead(c.Key)).Concat(Cases.Where(c => !IsRead(c.Key))).Select(c => c.Value))
                answers.Add(await IsDeniedAsync(HolderScope, m => send(m, w)) ? 'N' : 'Y');

            return new string(answers.ToArray());
        }
    }

    private static readonly string[] Changes = ["Project group GA", "Project group GB", "Environment S", "Environment P", "Environments S and P", "Channel of P2", "Step order of P2's process", "Interruption of P2/P", "Deploy R1 to S", "Deploy R1 to P", "Deploy R2 to S"];

    private static bool IsRead(string caseName) => !Changes.Contains(caseName);

    private static void HolderScope(ContainerBuilder builder) => builder.RegisterInstance<ICurrentUser>(new ScopedCaller(BuiltInRoleHolder)).SingleInstance();

    private async Task GrantBuiltInRoleAsync(string roleName, HeldAt at, World w)
    {
        await Run<ILifetimeScope>(scope => new BuiltInRoleSeeder().SeedAsync(scope));

        await Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>(async (teams, roles, scopedRoles) =>
        {
            var role = await roles.GetByNameAsync(roleName);
            var team = new Team { Name = "built-in role holders", SpaceId = 1 };
            await teams.AddAsync(team);
            await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = BuiltInRoleHolder });

            var held = new ScopedUserRole { TeamId = team.Id, UserRoleId = role.Id, SpaceId = at == HeldAt.System ? null : 1 };
            await scopedRoles.AddAsync(held);

            if (at == HeldAt.Group) await scopedRoles.SetProjectGroupScopeAsync(held.Id, [w.GroupA]);
            if (at is HeldAt.Project or HeldAt.ProjectInEnvironment) await scopedRoles.SetProjectScopeAsync(held.Id, [w.Project1]);
            if (at is HeldAt.Environment or HeldAt.ProjectInEnvironment) await scopedRoles.SetEnvironmentScopeAsync(held.Id, [w.Staging]);
        });
    }

    private async Task<string> ListsAsync(World w)
    {
        var lists = new List<string>
        {
            await SeenAsync<GetProjectsRequest, GetProjectsResponse>("projects", new() { SpaceId = 1, PageIndex = 1, PageSize = 50 }, r => r.Data.Projects.Select(p => p.Id == w.Project1 ? "1" : "2")),
            await SeenAsync<ListProjectsRequest, ListProjectsResponse>("projects v1", new() { SpaceId = 1, Take = 50 }, r => r.Data.Items.Select(p => p.Id == w.Project1 ? "1" : "2")),
            await SeenAsync<GetProjectGroupsRequest, GetProjectGroupsResponse>("groups", new() { SpaceId = 1, PageIndex = 1, PageSize = 50 }, r => r.Data.ProjectGroups.Select(g => g.Id == w.GroupA ? "A" : "B")),
            await SeenAsync<GetEnvironmentsRequest, GetEnvironmentsResponse>("environments", new() { SpaceId = 1, PageIndex = 1, PageSize = 50 }, r => r.Data.Environments.Select(e => e.Id == w.Staging ? "S" : "P")),
            await SeenAsync<GetMachinesRequest, GetMachinesResponse>("machines", new() { SpaceId = 1, PageIndex = 1, PageSize = 50 }, r => r.Data.Machines.Select(m => m.Id == w.MachineS ? "S" : "P")),
            await SeenAsync<GetChannelsRequest, GetChannelsResponse>("channels", new() { SpaceId = 1, PageIndex = 1, PageSize = 50 }, r => r.Data.Channels.Select(c => c.Id == w.Channel1 ? "1" : "2")),
            await SeenAsync<GetVariableSetsRequest, GetVariableSetsResponse>("variable sets", new() { SpaceId = 1, PageIndex = 1, PageSize = 50 }, r => r.Data.VariableSets.Select(v => v.Id == w.VariableSet1 ? "1" : v.Id == w.VariableSet2 ? "2" : "L")),
            await SeenAsync<GetServerTaskListRequest, GetServerTaskListResponse>("tasks of P1", new() { ProjectId = w.Project1, PageIndex = 1, PageSize = 50 }, r => r.Data.Items.Select(t => t.Id == w.Task1S ? "1S" : t.Id == w.Task1P ? "1P" : t.Id == w.Task2P ? "2P" : "H")),
            await SeenAsync<GetEventsRequest, GetEventsResponse>("events", new() { SpaceId = 1, Take = 50 }, r => r.Data.Events.Select(e => e.Id == w.Event1S ? "1S" : e.Id == w.Event2P ? "2P" : e.Id == w.EventUnbound ? "-" : null).Where(e => e != null)),
            await SeenAsync<GetReleasesRequest, GetReleasesResponse>("releases", new() { SpaceId = 1, ProjectId = w.Project1, PageIndex = 1, PageSize = 50 }, r => r.Data.Releases.Select(x => x.Id == w.Release1 ? "1" : "2")),
            await SeenAsync<GetProjectSummariesRequest, GetProjectSummariesResponse>("dashboard", new() { SpaceId = 1 }, r => r.Data.Items.Select(d => d.DeploymentId == w.Deployment1S ? "1S" : d.DeploymentId == w.Deployment1P ? "1P" : "2P"))
        };

        return string.Join(" | ", lists);
    }

    private async Task<string> SeenAsync<TRequest, TResponse>(string list, TRequest request, Func<TResponse, IEnumerable<string>> seen) where TRequest : class, Mediator.Net.Contracts.IRequest where TResponse : class, Mediator.Net.Contracts.IResponse
    {
        try
        {
            var response = await Run<IMediator, TResponse>(m => m.RequestAsync<TRequest, TResponse>(request), HolderScope);

            return $"{list}: {string.Join(",", seen(response).Order())}";
        }
        catch (Squid.Core.Services.Authorization.Exceptions.PermissionDeniedException)
        {
            return $"{list}: refused";
        }
        catch (Squid.Core.Services.Authorization.Exceptions.PrivateProjectException)
        {
            return $"{list}: missing";
        }
    }

    // Recorded on f4636ed6, not worked out by hand.
    private static readonly Dictionary<string, string> AccessBeforeProjectAccess = new()
    {
        ["System Administrator/System"] = "YYYYYYYYYYYYYYYYYYYYYYYYYYYYYYYYYYYYY projects: 1,2 | projects v1: 1,2 | groups: A,B | environments: P,S | machines: P,S | channels: 1,2 | variable sets: 1,2,L | tasks of P1: 1P,1S | events: -,1S,2P | releases: 1 | dashboard: 1P,1S,2P",
        ["System Administrator/Space"] = "NNNNNNNNNNNNNYYYNNNNNNNNNYNNNNNNNNNNN projects: refused | projects v1: refused | groups: refused | environments: refused | machines: refused | channels: refused | variable sets: refused | tasks of P1: 1P,1S | events: refused | releases: refused | dashboard: refused",
        ["System Administrator/Group"] = "NNNNNNNNNNNNNYNYNNNNNNNNNNNNNNNNNNNNN projects: refused | projects v1: refused | groups: refused | environments: refused | machines: refused | channels: refused | variable sets: refused | tasks of P1: 1P,1S | events: refused | releases: refused | dashboard: refused",
        ["System Administrator/Project"] = "NNNNNNNNNNNNNYNYNNNNNNNNNNNNNNNNNNNNN projects: refused | projects v1: refused | groups: refused | environments: refused | machines: refused | channels: refused | variable sets: refused | tasks of P1: 1P,1S | events: refused | releases: refused | dashboard: refused",
        ["System Administrator/Environment"] = "NNNNNNNNNNNNNNNYNNNNNNNNNYNNNNNNNNNNN projects: refused | projects v1: refused | groups: refused | environments: refused | machines: refused | channels: refused | variable sets: refused | tasks of P1: 1S | events: refused | releases: refused | dashboard: refused",
        ["System Administrator/ProjectInEnvironment"] = "NNNNNNNNNNNNNNNYNNNNNNNNNNNNNNNNNNNNN projects: refused | projects v1: refused | groups: refused | environments: refused | machines: refused | channels: refused | variable sets: refused | tasks of P1: 1S | events: refused | releases: refused | dashboard: refused",
        ["Space Owner/System"] = "YYYYYYYYYYYYYYYYYYYYYYYYYYYYYYYYYYYYY projects: 1,2 | projects v1: 1,2 | groups: A,B | environments: P,S | machines: P,S | channels: 1,2 | variable sets: 1,2,L | tasks of P1: 1P,1S | events: -,1S,2P | releases: 1 | dashboard: 1P,1S,2P",
        ["Space Owner/Space"] = "YYYYYYYYYYYYYYYYYYYYYYYYYYYYYYYYYYYYY projects: 1,2 | projects v1: 1,2 | groups: A,B | environments: P,S | machines: P,S | channels: 1,2 | variable sets: 1,2,L | tasks of P1: 1P,1S | events: -,1S,2P | releases: 1 | dashboard: 1P,1S,2P",
        ["Space Owner/Group"] = "YNYYNYYNYYNNNYNYNYNNYNNYNNYNYYYNNNYYN projects: 1 | projects v1: 1 | groups: A | environments: P,S | machines: P,S | channels: 1 | variable sets: 1,L | tasks of P1: 1P,1S | events: -,1S | releases: 1 | dashboard: 1P,1S",
        ["Space Owner/Project"] = "YNYNNYYNYYNNNYNYNYNNYNNYNNNNYYYNNNYYN projects: 1 | projects v1: 1 | groups: A | environments: P,S | machines: P,S | channels: 1 | variable sets: 1,L | tasks of P1: 1P,1S | events: -,1S | releases: 1 | dashboard: 1P,1S",
        ["Space Owner/Environment"] = "YYYYYYNYYNNYYNNYYYYYYYYNYYYYYNNYYNYNY projects: 1,2 | projects v1: 1,2 | groups: A,B | environments: S | machines: S | channels: 1,2 | variable sets: 1,2,L | tasks of P1: 1S | events: -,1S | releases: 1 | dashboard: 1S",
        ["Space Owner/ProjectInEnvironment"] = "YNYNNYNNYNNNNNNYNYNNYNNNNNNNYNNNNNYNN projects: 1 | projects v1: 1 | groups: A | environments: S | machines: S | channels: 1 | variable sets: 1,L | tasks of P1: 1S | events: -,1S | releases: 1 | dashboard: 1S",
        ["Project Deployer/System"] = "YYYYYYYYYYYYYYYYYYYYYYYYYYNNNNNNNYYYY projects: 1,2 | projects v1: 1,2 | groups: A,B | environments: P,S | machines: P,S | channels: 1,2 | variable sets: 1,2,L | tasks of P1: 1P,1S | events: -,1S,2P | releases: 1 | dashboard: 1P,1S,2P",
        ["Project Deployer/Space"] = "YYYYYYYYYYYYYYYYYYYYYYYYYYNNNNNNNYYYY projects: 1,2 | projects v1: 1,2 | groups: A,B | environments: P,S | machines: P,S | channels: 1,2 | variable sets: 1,2,L | tasks of P1: 1P,1S | events: -,1S,2P | releases: 1 | dashboard: 1P,1S,2P",
        ["Project Deployer/Group"] = "YNYYNYYNYYNNNYNYNYNNYNNYNNNNNNNNNNYYN projects: 1 | projects v1: 1 | groups: A | environments: P,S | machines: P,S | channels: 1 | variable sets: 1,L | tasks of P1: 1P,1S | events: -,1S | releases: 1 | dashboard: 1P,1S",
        ["Project Deployer/Project"] = "YNYNNYYNYYNNNYNYNYNNYNNYNNNNNNNNNNYYN projects: 1 | projects v1: 1 | groups: A | environments: P,S | machines: P,S | channels: 1 | variable sets: 1,L | tasks of P1: 1P,1S | events: -,1S | releases: 1 | dashboard: 1P,1S",
        ["Project Deployer/Environment"] = "YYYYYYNYYNNYYNNYYYYYYYYNYYNNNNNNNNYNY projects: 1,2 | projects v1: 1,2 | groups: A,B | environments: S | machines: S | channels: 1,2 | variable sets: 1,2,L | tasks of P1: 1S | events: -,1S | releases: 1 | dashboard: 1S",
        ["Project Deployer/ProjectInEnvironment"] = "YNYNNYNNYNNNNNNYNYNNYNNNNNNNNNNNNNYNN projects: 1 | projects v1: 1 | groups: A | environments: S | machines: S | channels: 1 | variable sets: 1,L | tasks of P1: 1S | events: -,1S | releases: 1 | dashboard: 1S",
        ["Project Contributor/System"] = "YYYYYYYYYYYYYYYYYYYYYYYYYYNNNNNYYNNNN projects: 1,2 | projects v1: 1,2 | groups: A,B | environments: P,S | machines: P,S | channels: 1,2 | variable sets: 1,2,L | tasks of P1: 1P,1S | events: -,1S,2P | releases: 1 | dashboard: 1P,1S,2P",
        ["Project Contributor/Space"] = "YYYYYYYYYYYYYYYYYYYYYYYYYYNNNNNYYNNNN projects: 1,2 | projects v1: 1,2 | groups: A,B | environments: P,S | machines: P,S | channels: 1,2 | variable sets: 1,2,L | tasks of P1: 1P,1S | events: -,1S,2P | releases: 1 | dashboard: 1P,1S,2P",
        ["Project Contributor/Group"] = "YNYYNYYNYYNNNYNYNYNNYNNYNNNNNNNNNNNNN projects: 1 | projects v1: 1 | groups: A | environments: P,S | machines: P,S | channels: 1 | variable sets: 1,L | tasks of P1: 1P,1S | events: -,1S | releases: 1 | dashboard: 1P,1S",
        ["Project Contributor/Project"] = "YNYNNYYNYYNNNYNYNYNNYNNYNNNNNNNNNNNNN projects: 1 | projects v1: 1 | groups: A | environments: P,S | machines: P,S | channels: 1 | variable sets: 1,L | tasks of P1: 1P,1S | events: -,1S | releases: 1 | dashboard: 1P,1S",
        ["Project Contributor/Environment"] = "YYYYYYNYYNNYYNNYYYYYYYYNYYNNNNNYYNNNN projects: 1,2 | projects v1: 1,2 | groups: A,B | environments: S | machines: S | channels: 1,2 | variable sets: 1,2,L | tasks of P1: 1S | events: -,1S | releases: 1 | dashboard: 1S",
        ["Project Contributor/ProjectInEnvironment"] = "YNYNNYNNYNNNNNNYNYNNYNNNNNNNNNNNNNNNN projects: 1 | projects v1: 1 | groups: A | environments: S | machines: S | channels: 1 | variable sets: 1,L | tasks of P1: 1S | events: -,1S | releases: 1 | dashboard: 1S",
        ["Project Viewer/System"] = "YYYYYYYYYYYYYYYYYYYYYYYYYYNNNNNNNNNNN projects: 1,2 | projects v1: 1,2 | groups: A,B | environments: P,S | machines: P,S | channels: 1,2 | variable sets: 1,2,L | tasks of P1: 1P,1S | events: -,1S,2P | releases: 1 | dashboard: 1P,1S,2P",
        ["Project Viewer/Space"] = "YYYYYYYYYYYYYYYYYYYYYYYYYYNNNNNNNNNNN projects: 1,2 | projects v1: 1,2 | groups: A,B | environments: P,S | machines: P,S | channels: 1,2 | variable sets: 1,2,L | tasks of P1: 1P,1S | events: -,1S,2P | releases: 1 | dashboard: 1P,1S,2P",
        ["Project Viewer/Group"] = "YNYYNYYNYYNNNYNYNYNNYNNYNNNNNNNNNNNNN projects: 1 | projects v1: 1 | groups: A | environments: P,S | machines: P,S | channels: 1 | variable sets: 1,L | tasks of P1: 1P,1S | events: -,1S | releases: 1 | dashboard: 1P,1S",
        ["Project Viewer/Project"] = "YNYNNYYNYYNNNYNYNYNNYNNYNNNNNNNNNNNNN projects: 1 | projects v1: 1 | groups: A | environments: P,S | machines: P,S | channels: 1 | variable sets: 1,L | tasks of P1: 1P,1S | events: -,1S | releases: 1 | dashboard: 1P,1S",
        ["Project Viewer/Environment"] = "YYYYYYNYYNNYYNNYYYYYYYYNYYNNNNNNNNNNN projects: 1,2 | projects v1: 1,2 | groups: A,B | environments: S | machines: S | channels: 1,2 | variable sets: 1,2,L | tasks of P1: 1S | events: -,1S | releases: 1 | dashboard: 1S",
        ["Project Viewer/ProjectInEnvironment"] = "YNYNNYNNYNNNNNNYNYNNYNNNNNNNNNNNNNNNN projects: 1 | projects v1: 1 | groups: A | environments: S | machines: S | channels: 1 | variable sets: 1,L | tasks of P1: 1S | events: -,1S | releases: 1 | dashboard: 1S",
        ["Environment Manager/System"] = "NNNNNYYNNNNNNYYYNNNNNNNYNYNNYYYNNNNNN projects: refused | projects v1: refused | groups: refused | environments: P,S | machines: P,S | channels: refused | variable sets: refused | tasks of P1: 1P,1S | events: refused | releases: refused | dashboard: refused",
        ["Environment Manager/Space"] = "NNNNNYYNNNNNNYYYNNNNNNNYNYNNYYYNNNNNN projects: refused | projects v1: refused | groups: refused | environments: P,S | machines: P,S | channels: refused | variable sets: refused | tasks of P1: 1P,1S | events: refused | releases: refused | dashboard: refused",
        ["Environment Manager/Group"] = "NNNNNYYNNNNNNYNYNNNNNNNYNNNNYYYNNNNNN projects: refused | projects v1: refused | groups: refused | environments: P,S | machines: P,S | channels: refused | variable sets: refused | tasks of P1: 1P,1S | events: refused | releases: refused | dashboard: refused",
        ["Environment Manager/Project"] = "NNNNNYYNNNNNNYNYNNNNNNNYNNNNYYYNNNNNN projects: refused | projects v1: refused | groups: refused | environments: P,S | machines: P,S | channels: refused | variable sets: refused | tasks of P1: 1P,1S | events: refused | releases: refused | dashboard: refused",
        ["Environment Manager/Environment"] = "NNNNNYNNNNNNNNNYNNNNNNNNNYNNYNNNNNNNN projects: refused | projects v1: refused | groups: refused | environments: S | machines: S | channels: refused | variable sets: refused | tasks of P1: 1S | events: refused | releases: refused | dashboard: refused",
        ["Environment Manager/ProjectInEnvironment"] = "NNNNNYNNNNNNNNNYNNNNNNNNNNNNYNNNNNNNN projects: refused | projects v1: refused | groups: refused | environments: S | machines: S | channels: refused | variable sets: refused | tasks of P1: 1S | events: refused | releases: refused | dashboard: refused",
        ["System Service Account/System"] = "NNNNNNNNNNNNNNNNNNNNNNNYNNNNNNNNNNNNN projects: refused | projects v1: refused | groups: refused | environments: refused | machines: P,S | channels: refused | variable sets: refused | tasks of P1: refused | events: refused | releases: refused | dashboard: refused",
        ["System Service Account/Space"] = "NNNNNNNNNNNNNNNNNNNNNNNYNNNNNNNNNNNNN projects: refused | projects v1: refused | groups: refused | environments: refused | machines: P,S | channels: refused | variable sets: refused | tasks of P1: refused | events: refused | releases: refused | dashboard: refused",
        ["System Service Account/Group"] = "NNNNNNNNNNNNNNNNNNNNNNNYNNNNNNNNNNNNN projects: refused | projects v1: refused | groups: refused | environments: refused | machines: P,S | channels: refused | variable sets: refused | tasks of P1: refused | events: refused | releases: refused | dashboard: refused",
        ["System Service Account/Project"] = "NNNNNNNNNNNNNNNNNNNNNNNYNNNNNNNNNNNNN projects: refused | projects v1: refused | groups: refused | environments: refused | machines: P,S | channels: refused | variable sets: refused | tasks of P1: refused | events: refused | releases: refused | dashboard: refused",
        ["System Service Account/Environment"] = "NNNNNNNNNNNNNNNNNNNNNNNNNNNNNNNNNNNNN projects: refused | projects v1: refused | groups: refused | environments: refused | machines: S | channels: refused | variable sets: refused | tasks of P1: refused | events: refused | releases: refused | dashboard: refused",
        ["System Service Account/ProjectInEnvironment"] = "NNNNNNNNNNNNNNNNNNNNNNNNNNNNNNNNNNNNN projects: refused | projects v1: refused | groups: refused | environments: refused | machines: S | channels: refused | variable sets: refused | tasks of P1: refused | events: refused | releases: refused | dashboard: refused",
        ["Agent Publisher/System"] = "YYYYYYYYYYYYYYYYYYNYYYYYYYNNNNNNYNYYY projects: 1,2 | projects v1: 1,2 | groups: A,B | environments: P,S | machines: P,S | channels: refused | variable sets: 1,2,L | tasks of P1: 1P,1S | events: -,1S,2P | releases: 1 | dashboard: 1P,1S,2P",
        ["Agent Publisher/Space"] = "YYYYYYYYYYYYYYYYYYNYYYYYYYNNNNNNYNYYY projects: 1,2 | projects v1: 1,2 | groups: A,B | environments: P,S | machines: P,S | channels: refused | variable sets: 1,2,L | tasks of P1: 1P,1S | events: -,1S,2P | releases: 1 | dashboard: 1P,1S,2P",
        ["Agent Publisher/Group"] = "YNYYNYYNYYNNNYNYNYNNYNNYNNNNNNNNNNYYN projects: 1 | projects v1: 1 | groups: A | environments: P,S | machines: P,S | channels: refused | variable sets: 1,L | tasks of P1: 1P,1S | events: -,1S | releases: 1 | dashboard: 1P,1S",
        ["Agent Publisher/Project"] = "YNYNNYYNYYNNNYNYNYNNYNNYNNNNNNNNNNYYN projects: 1 | projects v1: 1 | groups: A | environments: P,S | machines: P,S | channels: refused | variable sets: 1,L | tasks of P1: 1P,1S | events: -,1S | releases: 1 | dashboard: 1P,1S",
        ["Agent Publisher/Environment"] = "YYYYYYNYYNNYYNNYYYNYYYYNYYNNNNNNYNYNY projects: 1,2 | projects v1: 1,2 | groups: A,B | environments: S | machines: S | channels: refused | variable sets: 1,2,L | tasks of P1: 1S | events: -,1S | releases: 1 | dashboard: 1S",
        ["Agent Publisher/ProjectInEnvironment"] = "YNYNNYNNYNNNNNNYNYNNYNNNNNNNNNNNNNYNN projects: 1 | projects v1: 1 | groups: A | environments: S | machines: S | channels: refused | variable sets: 1,L | tasks of P1: 1S | events: -,1S | releases: 1 | dashboard: 1S"
    };
}
