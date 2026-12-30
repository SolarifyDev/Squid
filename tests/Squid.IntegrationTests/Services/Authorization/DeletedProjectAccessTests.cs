using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Mediator.Net;
using Squid.IntegrationTests.Services.Authorization.Frozen;
using Squid.Message.Enums;
using Squid.Message.Requests.Deployments.Project;
using Squid.Message.Requests.Deployments.ProjectGroup;
using Squid.Message.Requests.ProjectTriggers;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>One project of <see cref="FrozenWorld"/> is deleted, and every caller makes every read before and after.</summary>
public class DeletedProjectAccessTests : FrozenWorldTestBase<DeletedProjectAccessTests>
{
    private const string OnItsGroup = "group Back";
    private const string ItsGroup = $"{nameof(GetProjectGroupRequest)} | Billing in Production";
    private const string GroupsOfItsSpace = $"{nameof(ListProjectGroupsRequest)} | in Main";

    /// <summary>Lists and reads of the project (and of a group shown for its sake), which is not there any more.</summary>
    private static readonly string[] ReadsOfTheProjectItself = [nameof(GetProjectRequest), nameof(GetProjectsRequest), nameof(ListProjectsRequest), nameof(GetProjectSummariesRequest), nameof(GetDeploymentSettingsRequest), nameof(GetProjectAccessRequest), nameof(ListProjectRolesRequest), nameof(ListProjectPeopleRequest), nameof(ListProjectAccessChangesRequest), nameof(GetProjectGroupsRequest), nameof(ListProjectGroupsRequest), nameof(GetMyProjectPermissionsRequest), nameof(GetAvailableProjectRolesRequest), nameof(ListProjectAccessCandidatesRequest)];

    // Ids, not how many there are.
    private static readonly Regex Number = new(@"(?<![=\d])\d+", RegexOptions.Compiled);

    public DeletedProjectAccessTests() : base("DeletedProjectAccess", "squid_it_deleted_project_access")
    {
    }

    // Nobody gets to see more. Who reached the project through the space, by name or as a member sees the same of everything that stays; a role on its group
    // no longer reaches any of it, whatever the access setting, because a deleted project is in no group.
    // An open project also shows its group to every member of the space: who saw the group for that alone sees it, and finds it in the list, no longer.
    [Theory]
    [InlineData(ProjectAccess.Private)]
    [InlineData(ProjectAccess.Open)]
    [InlineData(ProjectAccess.FollowsSpace)]
    public async Task WhatItLeaves_IsSeenByTheSamePeopleAsBefore(ProjectAccess access)
    {
        await SeedAsync();

        var neverOpened = await ReadGroupsInFullAsync();

        if (access != ProjectAccess.FollowsSpace) await RunSqlAsync(FrozenWorld.AccessSql(FrozenWorld.Billing, access));

        var whileThere = await ReadGroupsInFullAsync();
        var seesItsGroupForItAlone = WhereDifferent(ItsGroup, neverOpened, whileThere);
        var before = await ReadEverythingAsync();
        await DeleteProjectAsync(FrozenWorld.Billing);
        await RunSqlAsync($"DELETE FROM event WHERE id >= {FrozenWorld.FirstIdMadeLater}");
        var after = await ReadEverythingAsync();
        var afterwards = await ReadGroupsInFullAsync();

        var changed = before.Keys.Where(key => before[key] != after[key]).Select(key => (key.Read, key.Caller, Before: before[key], After: after[key])).ToList();

        Lines(changed.Where(answer => TellsMore(answer.Before, answer.After))).ShouldBeEmpty("deleting a project showed something to somebody who did not see it before");
        // Trigger discovery requires a live project, even when the caller retains a space-wide grant.
        var removedTriggers = changed.Where(a => a.Read is nameof(GetProjectTriggerTypesRequest) + " | Billing in Production"
            or nameof(GetGitTriggerSourcesRequest) + " | Billing in Production"
            or nameof(GetProjectTriggersRequest) + " | Billing in Production").ToList();
        removedTriggers.ShouldNotBeEmpty();
        removedTriggers.ShouldAllBe(a => a.After == "ProjectTriggerNotFoundException" || a.After == "PermissionDeniedException");
        Lines(changed.Except(removedTriggers).Where(answer => !answer.Caller.Contains(OnItsGroup, StringComparison.Ordinal) && !IsAboutTheProjectItself(answer.Read) && !(answer.Read == ItsGroup && seesItsGroupForItAlone.Contains(answer.Caller)))).ShouldBeEmpty("what a deleted project leaves behind is no longer seen as before");

        seesItsGroupForItAlone.Any().ShouldBe(access == ProjectAccess.Open, "only an open project shows its group to somebody without a role on it");
        WhereDifferent(GroupsOfItsSpace, neverOpened, whileThere).ShouldBe(seesItsGroupForItAlone, "the list shows the group to other callers than the group itself does");
        WhereDifferent(ItsGroup, neverOpened, afterwards).Intersect(seesItsGroupForItAlone).ShouldBeEmpty("the group is answered as if the project had never been open");
        Lines(seesItsGroupForItAlone.Where(caller => !ListsItsGroup(whileThere, caller) || ListsItsGroup(afterwards, caller)).Select(caller => (GroupsOfItsSpace, caller, whileThere[(GroupsOfItsSpace, caller)], afterwards[(GroupsOfItsSpace, caller)]))).ShouldBeEmpty("the list and the group itself change together");
    }

    private static List<string> WhereDifferent(string read, ConcurrentDictionary<(string Read, string Caller), string> one, ConcurrentDictionary<(string Read, string Caller), string> other) => one.Keys.Where(key => key.Read == read && one[key] != other[key]).Select(key => key.Caller).Order(StringComparer.Ordinal).ToList();

    private static bool ListsItsGroup(ConcurrentDictionary<(string Read, string Caller), string> answers, string caller) => answers[(GroupsOfItsSpace, caller)].Contains($"\"Id\":{FrozenWorld.Back},", StringComparison.Ordinal);

    private static bool TellsMore(string before, string after) => !Numbers(after).IsSubsetOf(Numbers(before));

    private static HashSet<string> Numbers(string answer) => Number.Matches(answer).Select(match => match.Value).ToHashSet();

    // The project's Runbooks, their processes and run history are deleted along with it.
    private static bool IsAboutTheProjectItself(string read) => ReadsOfTheProjectItself.Contains(read[..read.IndexOf(' ')])
        || (read.Contains("Billing", StringComparison.Ordinal) && read.Contains("Runbook", StringComparison.Ordinal));

    private static string Lines(IEnumerable<(string Read, string Caller, string Before, string After)> answers) => string.Join("\n", answers.Select(a => $"{a.Read} by {a.Caller}\n   before: {a.Before}\n   after:  {a.After}").Order(StringComparer.Ordinal));

    private Task<ConcurrentDictionary<(string Read, string Caller), string>> ReadEverythingAsync() => ReadAsync(FrozenReads.All().ToList(), FrozenReads.ReadAsync);

    private Task<ConcurrentDictionary<(string Read, string Caller), string>> ReadGroupsInFullAsync() => ReadAsync(FrozenReads.All().Where(read => read.Name is ItsGroup or GroupsOfItsSpace).ToList(), FrozenReads.ReadInFullAsync);

    private async Task<ConcurrentDictionary<(string Read, string Caller), string>> ReadAsync(List<FrozenMessage> reads, Func<IMediator, FrozenMessage, CancellationToken, Task<string>> readAsync)
    {
        var answers = new ConcurrentDictionary<(string, string), string>();

        await Parallel.ForEachAsync(FrozenCallers.Readers, new ParallelOptions { MaxDegreeOfParallelism = Workers }, async (caller, ct) =>
        {
            foreach (var read in reads)
            {
                await using var scope = ScopeOf(caller);

                answers[(read.Name, caller.Name)] = await readAsync(scope.Resolve<IMediator>(), read, ct);
            }
        });

        return answers;
    }
}
