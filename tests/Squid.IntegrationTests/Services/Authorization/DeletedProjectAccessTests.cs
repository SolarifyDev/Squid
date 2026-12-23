using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Mediator.Net;
using Squid.IntegrationTests.Services.Authorization.Frozen;
using Squid.Message.Enums;
using Squid.Message.Requests.Deployments.Project;
using Squid.Message.Requests.Deployments.ProjectGroup;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>One project of <see cref="FrozenWorld"/> is deleted, and every caller makes every read before and after.</summary>
public class DeletedProjectAccessTests : FrozenWorldTestBase<DeletedProjectAccessTests>
{
    private const string OnItsGroup = "group Back";

    /// <summary>Lists and reads of the project (and of a group shown for its sake), which is not there any more.</summary>
    private static readonly string[] ReadsOfTheProjectItself = [nameof(GetProjectRequest), nameof(GetProjectsRequest), nameof(ListProjectsRequest), nameof(GetProjectSummariesRequest), nameof(GetDeploymentSettingsRequest), nameof(GetProjectGroupsRequest), nameof(ListProjectGroupsRequest)];

    // Ids, not how many there are.
    private static readonly Regex Number = new(@"(?<![=\d])\d+", RegexOptions.Compiled);

    public DeletedProjectAccessTests() : base("DeletedProjectAccess", "squid_it_deleted_project_access")
    {
    }

    // Nobody gets to see more. Who reached the project through the space, by name or as a member sees the same of everything that stays; a role on its group
    // no longer reaches any of it, whatever the access setting, because a deleted project is in no group.
    [Theory]
    [InlineData(ProjectAccess.Private)]
    [InlineData(ProjectAccess.Open)]
    [InlineData(ProjectAccess.FollowsSpace)]
    public async Task WhatItLeaves_IsSeenByTheSamePeopleAsBefore(ProjectAccess access)
    {
        await SeedAsync();

        if (access != ProjectAccess.FollowsSpace) await RunSqlAsync(FrozenWorld.AccessSql(FrozenWorld.Billing, access));

        var before = await ReadEverythingAsync();
        await DeleteProjectAsync(FrozenWorld.Billing);
        await RunSqlAsync($"DELETE FROM event WHERE id >= {FrozenWorld.FirstIdMadeLater}");
        var after = await ReadEverythingAsync();

        var changed = before.Keys.Where(key => before[key] != after[key]).Select(key => (key.Read, key.Caller, Before: before[key], After: after[key])).ToList();

        Lines(changed.Where(answer => TellsMore(answer.Before, answer.After))).ShouldBeEmpty("deleting a project showed something to somebody who did not see it before");
        Lines(changed.Where(answer => !answer.Caller.Contains(OnItsGroup, StringComparison.Ordinal) && !IsAboutTheProjectItself(answer.Read))).ShouldBeEmpty("what a deleted project leaves behind is no longer seen as before");
    }

    private static bool TellsMore(string before, string after) => !Numbers(after).IsSubsetOf(Numbers(before));

    private static HashSet<string> Numbers(string answer) => Number.Matches(answer).Select(match => match.Value).ToHashSet();

    private static bool IsAboutTheProjectItself(string read) => ReadsOfTheProjectItself.Contains(read[..read.IndexOf(' ')]);

    private static string Lines(IEnumerable<(string Read, string Caller, string Before, string After)> answers) => string.Join("\n", answers.Select(a => $"{a.Read} by {a.Caller}\n   before: {a.Before}\n   after:  {a.After}").Order(StringComparer.Ordinal));

    private async Task<ConcurrentDictionary<(string Read, string Caller), string>> ReadEverythingAsync()
    {
        var answers = new ConcurrentDictionary<(string, string), string>();
        var reads = FrozenReads.All().ToList();

        await Parallel.ForEachAsync(FrozenCallers.Readers, new ParallelOptions { MaxDegreeOfParallelism = Workers }, async (caller, ct) =>
        {
            foreach (var read in reads)
            {
                await using var scope = ScopeOf(caller);

                answers[(read.Name, caller.Name)] = await FrozenReads.ReadAsync(scope.Resolve<IMediator>(), read, ct);
            }
        });

        return answers;
    }
}
