using System.Reflection;
using Mediator.Net;
using Mediator.Net.Context;
using Mediator.Net.Contracts;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Middlewares.Authorization;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.DataSeeding;
using Squid.IntegrationTests.Services.Authorization.Frozen;
using Squid.Message.Attributes;
using Squid.Message.Commands.Apps;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Commands.Spaces;
using Squid.Message.Enums;
using Squid.Message.Enums.Events;
using Squid.Message.Requests.Deployments.Project;
using Squid.Message.Requests.Deployments.Release;

namespace Squid.IntegrationTests.Services.Authorization;

/// <summary>Who may set who a project is open to, and what is left of it, asked by every caller of <see cref="FrozenWorld"/> through the real pipeline.</summary>
public class ProjectAccessChangeTests : FrozenWorldTestBase<ProjectAccessChangeTests>
{
    private static readonly string[] OwnersOfShopEverywhere =
    [
        "Space Owner on the space", "Space Owner on Shop", "Space Owner on group Front", "Space Owner on Shop or group Back", "Space Owner on every space",
        "Owner of both spaces", "Two teams: owner on Shop, owner in Production", "Everywhere on Shop", "Through the space's owners team"
    ];

    public ProjectAccessChangeTests() : base("ProjectAccessChange", "squid_it_project_access_change")
    {
    }

    // A role limited to one environment is not enough: the setting counts in all of them. With the roles of space owners turned into Project Owner the same people may.
    [Theory]
    [InlineData("Space Owner", ProjectAccess.Private)]
    [InlineData("Space Owner", ProjectAccess.Open)]
    [InlineData("Project Owner", ProjectAccess.Private)]
    [InlineData("Project Owner", ProjectAccess.Open)]
    public async Task OnlyOwnersOfTheProject_InEveryEnvironment_MaySetIt(string ownersHold, ProjectAccess access)
    {
        await SeedAsync();
        await TurnSpaceOwnersIntoAsync(ownersHold);

        var allowed = new List<string>();

        foreach (var caller in FrozenCallers.All)
        {
            var isAllowed = await IsAllowedAsync(caller, access);

            if (isAllowed) allowed.Add(caller.Name);

            (await StoredAsync()).ShouldBe(isAllowed ? [(FrozenWorld.Shop, FrozenWorld.Main, access)] : [], caller.Name);
            (await ChangesInHistoryAsync()).ShouldBe(isAllowed ? [("FollowsSpace", access.ToString())] : [], caller.Name);
            await RunSqlAsync($"DELETE FROM project_access; DELETE FROM event WHERE id >= {FrozenWorld.FirstIdMadeLater};");
        }

        allowed.ShouldBe(["System Administrator on every space", .. OwnersOfShopEverywhere, "Squid itself"], ignoreOrder: true);
    }

    [Fact]
    public async Task OnlyAChange_IsInTheHistory()
    {
        await SeedAsync();
        var owner = Named("Space Owner on Shop");

        foreach (var access in new[] { ProjectAccess.FollowsSpace, ProjectAccess.Private, ProjectAccess.Private, ProjectAccess.Open, ProjectAccess.FollowsSpace }) await SetAsync(owner, access);

        (await ChangesInHistoryAsync()).ShouldBe([("FollowsSpace", "Private"), ("Private", "Open"), ("Open", "FollowsSpace")]);
        (await Run<SquidDbContext, List<Event>>(db => db.Set<Event>().AsNoTracking().Where(e => e.Id >= FrozenWorld.FirstIdMadeLater).ToListAsync())).ShouldAllBe(e => e.Category == EventCategory.DocumentModified && e.SpaceId == FrozenWorld.Main && e.ProjectId == FrozenWorld.Shop && e.UserId == FrozenWorld.UserIdOf(owner));
    }

    [Theory]
    [InlineData(null)]
    [InlineData((ProjectAccess)3)]
    public async Task ASettingThatIsMissingOrUnknown_IsRefused_AndKeepsWhatWasSet(ProjectAccess? access)
    {
        await SeedAsync();
        await SetAsync(Named("Space Owner on Shop"), ProjectAccess.Private);

        await Should.ThrowAsync<FluentValidation.ValidationException>(() => SetAsync(Named("Space Owner on Shop"), access));

        (await StoredAsync()).ShouldBe([(FrozenWorld.Shop, FrozenWorld.Main, ProjectAccess.Private)]);
    }

    // Opening shows every member of the space what the caller has to see himself.
    [Fact]
    public async Task WhoDoesNotSeeTheProject_MayCloseItButNotOpenIt()
    {
        await SeedAsync();
        await RunSqlAsync($"DELETE FROM user_role_permission WHERE user_role_id = (SELECT id FROM user_role WHERE name = '{FrozenCallers.CustomRole}'); INSERT INTO user_role_permission (user_role_id, permission) SELECT id, 'ProjectAccessEdit' FROM user_role WHERE name = '{FrozenCallers.CustomRole}';");

        (await IsAllowedAsync(Named($"{FrozenCallers.CustomRole} on Shop"), ProjectAccess.Open)).ShouldBeFalse();
        (await IsAllowedAsync(Named($"{FrozenCallers.CustomRole} on Shop"), ProjectAccess.Private)).ShouldBeTrue();
    }

    [Fact]
    public async Task ARoleTakenAwayWhileTheChangeWaits_DoesNotCountAnyMore()
    {
        await SeedAsync();
        var owner = Named("Space Owner on Shop");
        Task<bool> change = null;

        await Run<SquidDbContext>(async db =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock({RoleGivingTransaction.LockKey})");
            await db.Database.ExecuteSqlAsync($"DELETE FROM scoped_user_role WHERE id = {FrozenWorld.UserIdOf(owner) * 10}");

            change = Task.Run(() => IsAllowedAsync(owner, ProjectAccess.Open));
            (await Task.WhenAny(change, Task.Delay(TimeSpan.FromSeconds(2)))).ShouldNotBe(change, "it waits for the change of roles");

            await transaction.CommitAsync();
        });

        (await change).ShouldBeFalse();
        (await StoredAsync()).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(ProjectAccess.FollowsSpace)]
    [InlineData(ProjectAccess.Private)]
    [InlineData(ProjectAccess.Open)]
    public async Task WhatIsSet_IsReadBack(ProjectAccess access)
    {
        await SeedAsync();
        await SetAsync(Named("Space Owner on Shop"), access);

        await using var scope = ScopeOf(Named("Project Viewer on Shop"));
        var read = await scope.Resolve<IMediator>().RequestAsync<GetProjectAccessRequest, GetProjectAccessResponse>(new GetProjectAccessRequest { SpaceId = FrozenWorld.Main, ProjectId = FrozenWorld.Shop });

        (read.Data.ProjectId, read.Data.Access).ShouldBe((FrozenWorld.Shop, access));
    }

    // Being open shows every member of the space the project, not who decides about it.
    [Fact]
    public async Task OfAnOpenProject_OnlyWhoHoldsARoleOnItReadsTheSetting()
    {
        await SeedAsync();
        var readers = await ReadersOfTheSettingAsync();
        var member = Named("Project Viewer on group Back in Production");

        await SetAsync(Named("Space Owner on Shop"), ProjectAccess.Open);

        (await ReadersOfTheSettingAsync()).ShouldBe(readers);
        readers.ShouldNotContain(member.Name);

        await using var scope = ScopeOf(member);
        (await scope.Resolve<IMediator>().RequestAsync<GetProjectRequest, GetProjectResponse>(new GetProjectRequest { SpaceId = FrozenWorld.Main, Id = FrozenWorld.Shop })).Data.Id.ShouldBe(FrozenWorld.Shop, "the member sees the open project itself");
    }

    // A role that reaches every space does not reach a private project, and what stays when the space goes is still that project's.
    [Fact]
    public async Task ADeletedSpace_KeepsWhatWasPrivateHidden()
    {
        await SeedAsync();
        await RunSqlAsync($"INSERT INTO project_access (project_id, space_id, access) VALUES ({FrozenWorld.OtherProject}, {FrozenWorld.Other}, 1);");
        (await SeesReleaseOfTheOtherSpaceAsync()).ShouldBeFalse();

        await using (var scope = ScopeOf(FrozenCallers.All.Single(caller => caller.IsInternal))) await scope.Resolve<IMediator>().SendAsync<DeleteSpaceCommand, DeleteSpaceResponse>(new DeleteSpaceCommand { Id = FrozenWorld.Other });

        (await SeesReleaseOfTheOtherSpaceAsync()).ShouldBeFalse("deleting a space showed what was private in it");

        await RunSqlAsync("DELETE FROM project_access;");
        (await SeesReleaseOfTheOtherSpaceAsync()).ShouldBeTrue("the release is still there, and only the setting hides it");
    }

    // Of what a space owner may send, limited in the same way, a project owner may send exactly the messages whose permissions the role holds, apart from one the message itself makes unnecessary.
    [Fact]
    public async Task AProjectOwner_MaySendWhatTheRoleHolds_WhereASpaceOwnerMay()
    {
        await SeedAsync();

        var messages = FrozenMessages.All().ToList();
        var callers = FrozenCallers.All.Where(caller => caller.Name.StartsWith("Space Owner on ", StringComparison.Ordinal)).ToList();
        var asSpaceOwner = await DecideAsync(callers, messages);
        await TurnSpaceOwnersIntoAsync("Project Owner");
        var asProjectOwner = await DecideAsync(callers, messages);

        var different = from caller in callers from row in Enumerable.Range(0, messages.Count) let expected = IsHeld(messages[row]) || asSpaceOwner[caller.Name][row] != 'Y' where expected ? asProjectOwner[caller.Name][row] == 'Y' != (asSpaceOwner[caller.Name][row] == 'Y') : asProjectOwner[caller.Name][row] == 'Y' select $"{messages[row].Name} by {caller.Name}: {asSpaceOwner[caller.Name][row]} -> {asProjectOwner[caller.Name][row]}";

        different.ShouldBeEmpty();
        asProjectOwner["Space Owner on Shop"].ShouldContain('Y');

        // A new version of an app, but no new app.
        string PublishingAnApp(string what) => string.Concat(callers.Select(caller => $"{asSpaceOwner[caller.Name][RowOf(what)]}{asProjectOwner[caller.Name][RowOf(what)]} ")).Trim();
        int RowOf(string what) => messages.FindIndex(message => message.Name == $"{nameof(PublishAppCommand)} | {what}");

        PublishingAnApp("naming nothing").Split(' ').ShouldAllBe(decisions => decisions == "Y-");
        PublishingAnApp("Shop in Test").Split(' ').ShouldContain("YY");

        static bool IsHeld(FrozenMessage message) => message.Type.GetCustomAttributes<RequiresPermissionAttribute>(true).All(needed => BuiltInRoles.ProjectOwner.Permissions.Contains(needed.Permission) || AuthorizationSpecification<IContext<IMessage>>.IsWaivedForNamed(needed, message.Create()));
    }

    private async Task<Dictionary<string, string>> DecideAsync(List<FrozenCaller> callers, List<FrozenMessage> messages)
    {
        var decisions = new Dictionary<string, string>();

        foreach (var caller in callers) decisions[caller.Name] = await DecideAllAsync(caller, messages, CancellationToken.None);

        return decisions;
    }

    private Task TurnSpaceOwnersIntoAsync(string role) => RunSqlAsync($"UPDATE scoped_user_role SET user_role_id = (SELECT id FROM user_role WHERE name = '{role}') WHERE user_role_id = (SELECT id FROM user_role WHERE name = 'Space Owner');");

    private async Task<bool> SeesReleaseOfTheOtherSpaceAsync()
    {
        await using var scope = ScopeOf(Named("Project Viewer on every space"));

        try
        {
            return (await scope.Resolve<IMediator>().RequestAsync<GetReleaseDetailRequest, GetReleaseDetailResponse>(new GetReleaseDetailRequest { SpaceId = FrozenWorld.Other, ReleaseId = FrozenWorld.OtherSpace.IdOf(ResourceKind.Release) })).Data != null;
        }
        catch (PrivateProjectException)
        {
            return false;
        }
    }

    private async Task<List<string>> ReadersOfTheSettingAsync()
    {
        var readers = new List<string>();

        foreach (var caller in FrozenCallers.All)
        {
            await using var scope = ScopeOf(caller);

            try
            {
                await scope.Resolve<IMediator>().RequestAsync<GetProjectAccessRequest, GetProjectAccessResponse>(new GetProjectAccessRequest { SpaceId = FrozenWorld.Main, ProjectId = FrozenWorld.Shop });
                readers.Add(caller.Name);
            }
            catch (Exception ex) when (ex is PermissionDeniedException or ResourceInUngrantedSpaceException)
            {
            }
        }

        return readers;
    }

    private async Task<bool> IsAllowedAsync(FrozenCaller caller, ProjectAccess access)
    {
        try
        {
            await SetAsync(caller, access);

            return true;
        }
        catch (Exception ex) when (ex is PermissionDeniedException or ResourceInUngrantedSpaceException)
        {
            return false;
        }
    }

    private async Task SetAsync(FrozenCaller caller, ProjectAccess? access)
    {
        await using var scope = ScopeOf(caller);

        await scope.Resolve<IMediator>().SendAsync<UpdateProjectAccessCommand, UpdateProjectAccessResponse>(new UpdateProjectAccessCommand { SpaceId = FrozenWorld.Main, ProjectId = FrozenWorld.Shop, Access = access });
    }

    private static FrozenCaller Named(string name) => FrozenCallers.All.Single(caller => caller.Name == name);

    private async Task<List<(int ProjectId, int SpaceId, ProjectAccess Access)>> StoredAsync() => (await Run<SquidDbContext, List<ProjectAccessSetting>>(db => db.Set<ProjectAccessSetting>().AsNoTracking().ToListAsync())).Select(a => (a.ProjectId, a.SpaceId, a.Access)).ToList();

    private async Task<List<(string Old, string New)>> ChangesInHistoryAsync()
    {
        var events = await Run<SquidDbContext, List<Event>>(db => db.Set<Event>().AsNoTracking().Where(e => e.Id >= FrozenWorld.FirstIdMadeLater).OrderBy(e => e.Id).ToListAsync());

        return events.SelectMany(e => System.Text.Json.JsonDocument.Parse(e.ReferencesJson).RootElement.GetProperty("Changes").EnumerateArray()).Select(change => (change.GetProperty("OldValue").GetString(), change.GetProperty("NewValue").GetString())).ToList();
    }
}
