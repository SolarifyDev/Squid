using System.Net.Http;
using Squid.E2ETests.Routing;

namespace Squid.E2ETests.Authentication;

public enum TeamChange { AddMember, RemoveMember, AssignRole, RemoveAssignment, ScopeAssignment, Rename, Delete }

/// <summary>One HTTP request changing a team.</summary>
public sealed record TeamChangeAttempt(HttpMethod Method, string Path, object Body)
{
    public Task<RoutingAnswer> SendAsync(RoutingCaller caller, HttpClient client, Credential credential, int spaceId) => caller.SendAsync(client, credential, Method, Path, Body, spaceId);
}

/// <summary>What a change needs besides the team in the route: an assignment and a member of the team, a user to add, a role to assign and the project to limit the assignment to.</summary>
public sealed record TeamChangeSubject(int AssignmentId, int MemberId, int UserToAdd, int RoleToAssign, int ProjectId);

/// <summary>Every change to a team, on its legacy route and on its canonical (<c>api/v2</c>) route.</summary>
public static class TeamChangeAttempts
{
    public static IEnumerable<object[]> EveryChange() =>
        from change in Enum.GetValues<TeamChange>()
        from canonical in new[] { false, true }
        from credential in Enum.GetValues<Credential>()
        select new object[] { change, canonical, credential };

    public static TeamChangeAttempt For(int routeTeamId, TeamChangeSubject subject, TeamChange change, bool canonical) => canonical ? Canonical(routeTeamId, subject, change) : Legacy(routeTeamId, subject, change);

    private static TeamChangeAttempt Legacy(int routeTeamId, TeamChangeSubject subject, TeamChange change) => change switch
    {
        TeamChange.AddMember => new TeamChangeAttempt(HttpMethod.Post, $"/api/teams/{routeTeamId}/members/add", new { userId = subject.UserToAdd }),
        TeamChange.RemoveMember => new TeamChangeAttempt(HttpMethod.Post, $"/api/teams/{routeTeamId}/members/remove", new { userId = subject.MemberId }),
        TeamChange.AssignRole => new TeamChangeAttempt(HttpMethod.Post, $"/api/teams/{routeTeamId}/roles/assign", new { userRoleId = subject.RoleToAssign }),
        TeamChange.RemoveAssignment => new TeamChangeAttempt(HttpMethod.Post, $"/api/teams/{routeTeamId}/roles/remove", new { scopedUserRoleId = subject.AssignmentId }),
        TeamChange.ScopeAssignment => new TeamChangeAttempt(HttpMethod.Post, $"/api/teams/{routeTeamId}/roles/{subject.AssignmentId}/scope", Scope(subject.ProjectId)),
        TeamChange.Rename => new TeamChangeAttempt(HttpMethod.Post, "/api/teams/update", new { id = routeTeamId, name = $"renamed-{Guid.NewGuid():N}" }),
        _ => new TeamChangeAttempt(HttpMethod.Post, "/api/teams/delete", new { id = routeTeamId })
    };

    private static TeamChangeAttempt Canonical(int routeTeamId, TeamChangeSubject subject, TeamChange change) => change switch
    {
        TeamChange.AddMember => new TeamChangeAttempt(HttpMethod.Post, $"/api/v2/teams/{routeTeamId}/members", new { userId = subject.UserToAdd }),
        TeamChange.RemoveMember => new TeamChangeAttempt(HttpMethod.Delete, $"/api/v2/teams/{routeTeamId}/members/{subject.MemberId}", null),
        TeamChange.AssignRole => new TeamChangeAttempt(HttpMethod.Post, $"/api/v2/teams/{routeTeamId}/role-assignments", new { userRoleId = subject.RoleToAssign }),
        TeamChange.RemoveAssignment => new TeamChangeAttempt(HttpMethod.Delete, $"/api/v2/teams/{routeTeamId}/role-assignments/{subject.AssignmentId}", null),
        TeamChange.ScopeAssignment => new TeamChangeAttempt(HttpMethod.Put, $"/api/v2/teams/{routeTeamId}/role-assignments/{subject.AssignmentId}/scope", Scope(subject.ProjectId)),
        TeamChange.Rename => new TeamChangeAttempt(HttpMethod.Put, $"/api/v2/teams/{routeTeamId}", new { name = $"renamed-{Guid.NewGuid():N}" }),
        _ => new TeamChangeAttempt(HttpMethod.Delete, $"/api/v2/teams/{routeTeamId}", null)
    };

    private static object Scope(int projectId) => new { projectIds = new[] { projectId }, environmentIds = Array.Empty<int>(), projectGroupIds = Array.Empty<int>() };
}
