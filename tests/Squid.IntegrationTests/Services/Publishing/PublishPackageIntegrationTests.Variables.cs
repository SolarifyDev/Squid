using Microsoft.EntityFrameworkCore;
using System.Linq;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.DeploymentExecution.Variables;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Core.Services.Deployments.Variables;
using Squid.Core.Services.Deployments.Variables.Exceptions;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.AppVariables;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Teams;
using Squid.Message.Commands.Deployments.Variable;
using Squid.Message.Commands.Publishing;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Variable;
using Squid.Message.Models.Publishing;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>An app's own variables, stored on publish: encrypted, one environment each, and in the snapshot the release deploys.</summary>
public partial class PublishPackageIntegrationTests
{
    private const string Secret = "postgres://app:hunter2@db/app";

    private static AppVariableModel Give(string name, string value, bool secret = true) => new() { Name = name, Value = value, IsSensitive = secret };

    private static AppVariableModel TakeAway(string name) => new() { Name = name, Remove = true };

    private static PublishPackageCommand WithVariables(Space space, string version, params AppVariableModel[] variables) => new() { SpaceId = space.SpaceId, PackageId = PackageId, Version = version, EnvironmentId = space.EnvironmentId, TargetRoles = [Role], Inputs = new() { ["hostPort"] = "8080" }, Variables = [.. variables] };

    private Task<PublishPackageResponseData> PublishWithAsync(Space space, string version, params AppVariableModel[] variables) => Run<IPublishService, PublishPackageResponseData>(p => p.PublishAsync(WithVariables(space, version, variables), CancellationToken.None));

    private Task<List<Variable>> StoredVariablesAsync() => QueryAsync(r => r.QueryNoTracking<Variable>(v => v.Name.StartsWith(AppVariableNames.Prefix)).OrderBy(v => v.Name).ThenBy(v => v.Id).ToListAsync());

    // What a deployment of the release gives the app in the environment.
    private async Task<List<string>> ReleasedAsync(int releaseId, int environmentId) => Named((await SnapshotOfAsync(releaseId)).Where(v => v.Scopes.All(s => s.ScopeValue == environmentId.ToString())));

    // As the deployment itself chooses between several by one name.
    private async Task<List<string>> ReleasedToAsync(int releaseId, VariableScopeContext target) => Named(VariableScopeEvaluator.Evaluate(await SnapshotOfAsync(releaseId), target));

    private static List<string> Named(IEnumerable<VariableDto> variables) => variables.Where(v => v.Name.StartsWith(AppVariableNames.Prefix)).Select(v => $"{v.Name[AppVariableNames.Prefix.Length..]}={v.Value}").Order().ToList();

    private async Task<List<VariableDto>> SnapshotOfAsync(int releaseId)
    {
        var release = await QueryAsync(r => r.QueryNoTracking<ReleaseEntity>(x => x.Id == releaseId).SingleAsync());
        var snapshot = await Run<IDeploymentSnapshotService, Squid.Message.Models.Deployments.Snapshots.VariableSetSnapshotDto>(s => s.LoadVariableSetSnapshotAsync(release.ProjectVariableSetSnapshotId, CancellationToken.None));

        return snapshot.Data.Variables;
    }

    [Fact]
    public async Task TheAppsVariables_AreStoredEncrypted_AndTheReleaseHasThem()
    {
        var space = await SetUpAsync();
        await PushAsync(space.SpaceId, DockerfileApp(), "1.0.0");

        var published = await PublishWithAsync(space, "1.0.0", Give("DATABASE_URL", Secret), Give("NODE_ENV", "production", secret: false), new AppVariableModel { Name = "SECRET_KEY", Generate = true });

        var stored = await StoredVariablesAsync();

        stored.Select(v => (v.Name, v.IsSensitive)).ShouldBe([(AppVariableNames.Name("DATABASE_URL"), true), (AppVariableNames.Name("NODE_ENV"), false), (AppVariableNames.Name("SECRET_KEY"), true)]);
        stored[0].Value.ShouldNotContain("hunter2", Case.Sensitive, "a secret is not in the database in plain text");
        stored[1].Value.ShouldBe("production");

        var released = await ReleasedAsync(published.ReleaseId, space.EnvironmentId);

        released.ShouldContain($"DATABASE_URL={Secret}");
        released.ShouldContain("NODE_ENV=production");
        released.ShouldContain(v => System.Text.RegularExpressions.Regex.IsMatch(v, "^SECRET_KEY=[0-9a-f]{64}$"));
    }

    [Fact]
    public async Task ANewVersion_KeepsWhatItsRequestDoesNotName_AndTheProcessIsUntouched()
    {
        var space = await SetUpAsync();
        await PushAsync(space.SpaceId, DockerfileApp("one"), "1.0.0");
        await PushAsync(space.SpaceId, DockerfileApp("two"), "1.0.1");

        var first = await PublishWithAsync(space, "1.0.0", Give("A", "1"), Give("B", "2"), new AppVariableModel { Name = "KEY", Generate = true });
        var before = await ReleasedAsync(first.ReleaseId, space.EnvironmentId);

        var second = await PublishWithAsync(space, "1.0.1", Give("B", "changed"), new AppVariableModel { Name = "KEY", Generate = true });

        second.ProcessUpdated.ShouldBeFalse("only values changed");
        (await ReleasedAsync(second.ReleaseId, space.EnvironmentId)).ShouldBe(before.Select(v => v == "B=2" ? "B=changed" : v), "the random key is kept too");
        (await ReleasedAsync(first.ReleaseId, space.EnvironmentId)).ShouldBe(before, "going back to the first version goes back to its values");
    }

    [Fact]
    public async Task ARemovedVariable_IsGone_AndTheLastOneTakesTheVariablesOutOfTheProcess()
    {
        var space = await SetUpAsync();
        await PushAsync(space.SpaceId, DockerfileApp("one"), "1.0.0");
        await PushAsync(space.SpaceId, DockerfileApp("two"), "1.0.1");
        await PushAsync(space.SpaceId, DockerfileApp("three"), "1.0.2");

        await PublishWithAsync(space, "1.0.0", Give("A", "1"), Give("B", ""));

        var second = await PublishWithAsync(space, "1.0.1", TakeAway("a"));

        (await ReleasedAsync(second.ReleaseId, space.EnvironmentId)).ShouldBe(["B="], "an empty value is a value; a removed variable is not there at all");

        var third = await PublishWithAsync(space, "1.0.2", TakeAway("B"));

        third.ProcessUpdated.ShouldBeTrue();
        (await StoredVariablesAsync()).ShouldBeEmpty();

        var variableIds = await QueryAsync(r => r.QueryNoTracking<Variable>().Select(v => v.Id).ToListAsync());

        (await QueryAsync(r => r.QueryNoTracking<VariableScope>().Select(x => x.VariableId).ToListAsync())).ShouldBeSubsetOf(variableIds, "no scope is left behind");
    }

    [Fact]
    public async Task EachEnvironment_HasItsOwnValues()
    {
        var space = await SetUpAsync();
        var staging = await AddEnvironmentAsync(space, "Staging");
        await PushAsync(space.SpaceId, DockerfileApp(), "1.0.0");

        await PublishWithAsync(space, "1.0.0", Give("A", "prod"));

        var promoted = await PublishWithAsync(staging, "1.0.0", Give("A", "staging"));

        (await ReleasedAsync(promoted.ReleaseId, space.EnvironmentId)).ShouldBe(["A=prod"]);
        (await ReleasedAsync(promoted.ReleaseId, staging.EnvironmentId)).ShouldBe(["A=staging"]);
    }

    [Fact]
    public async Task WhatSomebodyMadeOnTheVariablesPage_IsNeverTouched_AndTheClashIsSaid()
    {
        var space = await SetUpAsync();
        var staging = await AddEnvironmentAsync(space, "Staging");
        await PushAsync(space.SpaceId, DockerfileApp("one"), "1.0.0");
        await PushAsync(space.SpaceId, DockerfileApp("two"), "1.0.1");
        var first = await PublishWithAsync(space, "1.0.0");
        var variableSetId = (await ProjectAsync(first.ProjectId)).VariableSetId;

        await Run<IVariableDataProvider>(variables => variables.AddVariablesAsync(variableSetId, [new Variable { Name = AppVariableNames.Name("A"), Value = "by hand", Type = VariableType.String }, new Variable { Name = "A", Value = "another thing", Type = VariableType.String }], CancellationToken.None));
        await PublishWithAsync(staging, "1.0.1", Give("A", "staging", secret: false));
        var before = await StoredVariablesAsync();

        var preview = await Run<IPublishService, PublishPreviewDto>(p => p.PreviewAsync(WithVariables(space, "1.0.1", Give("A", "prod", secret: false)), CancellationToken.None));
        await PublishWithAsync(space, "1.0.1", Give("A", "prod", secret: false));

        preview.Variables.Single().AlsoOnVariablesPage.ShouldBeTrue();
        (await StoredVariablesAsync()).Take(2).Select(v => (v.Id, v.Value)).ShouldBe(before.Select(v => (v.Id, v.Value)), "the one made by hand and the other environment's are the same rows as before");
        (await StoredVariablesAsync()).Select(v => v.Value).ShouldBe(["by hand", "staging", "prod"]);
        (await QueryAsync(r => r.QueryNoTracking<Variable>(v => v.Name == "A").SingleAsync())).Value.ShouldBe("another thing", "a variable of the project that is not the app's");
    }

    /// <summary>Both were planned when there was none: the second must not replace the key the first one's app already runs with.</summary>
    [Fact]
    public async Task TwoRandomValuesPlannedAtOnce_TheFirstOneStays()
    {
        var space = await SetUpAsync();
        await PushAsync(space.SpaceId, DockerfileApp(), "1.0.0");
        var variableSetId = (await ProjectAsync((await PublishWithAsync(space, "1.0.0")).ProjectId)).VariableSetId;

        Task<bool> StoreAsync(string value) => Run<IAppVariableDataProvider, bool>(d => d.ApplyAsync(variableSetId, space.EnvironmentId, [new PlannedAppVariable("KEY", AppVariableChange.Generate, true, value)], CancellationToken.None));

        (await StoreAsync("first")).ShouldBeTrue();
        var kept = await StoredVariablesAsync();

        (await StoreAsync("second")).ShouldBeFalse();
        (await StoredVariablesAsync()).Select(v => (v.Id, v.Value)).ShouldBe(kept.Select(v => (v.Id, v.Value)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PublishingTheSameVersionAgain_DeploysTheCorrectedValue(bool onTheVariablesPage)
    {
        var space = await SetUpAsync();
        await PushAsync(space.SpaceId, DockerfileApp(), "1.0.0");

        var first = await PublishWithAsync(space, "1.0.0", Give("A", "wrong"));

        if (onTheVariablesPage) await CorrectOnTheVariablesPageAsync(first.ProjectId, "right");

        var again = await PublishWithAsync(space, "1.0.0", onTheVariablesPage ? [] : [Give("A", "right")]);

        again.ReleaseId.ShouldBe(first.ReleaseId);
        (await ReleasedAsync(again.ReleaseId, space.EnvironmentId)).ShouldBe(["A=right"]);
    }

    private async Task CorrectOnTheVariablesPageAsync(int projectId, string value)
    {
        var set = await Run<IVariableService, VariableSetDto>(async s => await s.GetVariableSetByIdAsync((await ProjectAsync(projectId)).VariableSetId, CancellationToken.None));
        var variables = set.Variables.Select(v => new VariableModel { Name = v.Name, Value = v.Name.StartsWith(AppVariableNames.Prefix) ? value : v.Value, IsSensitive = v.IsSensitive, Type = v.Type, SortOrder = v.SortOrder, Scopes = v.Scopes.Select(s => new VariableScopeModel { ScopeType = s.ScopeType, ScopeValue = s.ScopeValue }).ToList() }).ToList();

        await Run<IVariableService, VariableSetDto>(s => s.UpdateVariableSetAsync(new UpdateVariableSetCommand { Id = set.Id, Name = set.Name, Description = set.Description, OwnerId = set.OwnerId, OwnerType = set.OwnerType, SpaceId = set.SpaceId, Version = set.Version, Variables = variables }, CancellationToken.None));
    }

    [Fact]
    public async Task AVersionPublishedBeforeTheAppHadVariables_IsRefused_AndNothingIsStored()
    {
        var space = await SetUpAsync();
        await PushAsync(space.SpaceId, DockerfileApp(), "1.0.0");
        await PublishWithAsync(space, "1.0.0");

        (await Should.ThrowAsync<RecipeInputInvalidException>(() => PublishWithAsync(space, "1.0.0", Give("A", "1")))).Message.ShouldContain("Upload the app again as a new version");

        (await StoredVariablesAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task ASavedVariablesPage_ThatWasOpenedBefore_DoesNotTakeThemAway()
    {
        var space = await SetUpAsync();
        await PushAsync(space.SpaceId, DockerfileApp("one"), "1.0.0");
        await PushAsync(space.SpaceId, DockerfileApp("two"), "1.0.1");

        var first = await PublishWithAsync(space, "1.0.0");
        var variableSetId = (await ProjectAsync(first.ProjectId)).VariableSetId;
        var opened = await Run<IVariableService, VariableSetDto>(s => s.GetVariableSetByIdAsync(variableSetId, CancellationToken.None));

        await PublishWithAsync(space, "1.0.1", Give("A", "1"));

        var stale = new UpdateVariableSetCommand { Id = variableSetId, Name = opened.Name, Description = opened.Description, OwnerId = opened.OwnerId, OwnerType = opened.OwnerType, SpaceId = opened.SpaceId, Version = opened.Version, Variables = [] };

        await Should.ThrowAsync<VariableSetVersionConflictException>(() => Run<IVariableService, VariableSetDto>(s => s.UpdateVariableSetAsync(stale, CancellationToken.None)));
        (await StoredVariablesAsync()).Count.ShouldBe(1);
    }

    [Fact]
    public async Task TwoPublishesAtOnce_LeaveEachVariableOnce()
    {
        var space = await SetUpAsync();
        await PushAsync(space.SpaceId, DockerfileApp(), "1.0.0");

        await Task.WhenAll(Enumerable.Range(0, 4).Select(i => PublishWithAsync(space, "1.0.0", Give("A", $"{i}"), new AppVariableModel { Name = "KEY", Generate = true })));

        (await StoredVariablesAsync()).Select(v => v.Name).ShouldBe([AppVariableNames.Name("A"), AppVariableNames.Name("KEY")]);
    }

    [Fact]
    public async Task ThePreview_WritesNothing_AndShowsNoValue()
    {
        var space = await SetUpAsync();
        await PushAsync(space.SpaceId, DockerfileApp(), "1.0.0");
        var before = await RowsAsync();

        var preview = await Run<IPublishService, PublishPreviewDto>(p => p.PreviewAsync(WithVariables(space, "1.0.0", Give("A", "hunter2")), CancellationToken.None));

        (await RowsAsync()).ShouldBe(before);
        preview.Variables.Single().Change.ShouldBe(AppVariableChange.Set);
        System.Text.Json.JsonSerializer.Serialize(preview).ShouldNotContain("hunter2");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WhoMayNotEditVariables_PublishesWithTheStoredOnes_AndChangesNone(bool mayEdit)
    {
        var world = await SetUpScopedAsync();
        await PushAsync(world.Space.SpaceId, DockerfileApp("one"), "1.0.0");
        await PushAsync(world.Space.SpaceId, DockerfileApp("two"), "1.0.1");
        await PublishWithAsync(world.Space, "1.0.0", Give("A", "1"));

        var userId = await GrantPublisherAsync(world, "unrestricted");
        if (!mayEdit) await TakePermissionAwayAsync("publisher-unrestricted", Permission.VariableEdit);
        var before = await RowsAsync();

        var changing = await Record.ExceptionAsync(() => SendAsAsync(userId, WithVariables(world.Space, "1.0.1", Give("A", "2"))));

        if (mayEdit) changing.ShouldBeNull();
        else changing.ShouldBeOfType<PermissionDeniedException>().Permission.ShouldBe(Permission.VariableEdit);

        if (!mayEdit) (await RowsAsync()).ShouldBe(before);

        await SendAsAsync(userId, WithVariables(world.Space, "1.0.1"));

        var release = await QueryAsync(r => r.QueryNoTracking<ReleaseEntity>(x => x.Version == "1.0.1").SingleAsync());

        (await ReleasedAsync(release.Id, world.Space.EnvironmentId)).ShouldBe([mayEdit ? "A=2" : "A=1"]);
    }

    [Fact]
    public async Task WhoMayNotSeeVariables_LearnsNothingByNamingThem_AndPublishesWithoutNamingAny()
    {
        var world = await SetUpScopedAsync();
        await PushAsync(world.Space.SpaceId, DockerfileApp("one"), "1.0.0");
        await PushAsync(world.Space.SpaceId, DockerfileApp("two"), "1.0.1");
        await PublishWithAsync(world.Space, "1.0.0", Give("A", "1"));

        var userId = await GrantPublisherAsync(world, "unrestricted");
        await TakePermissionAwayAsync("publisher-unrestricted", Permission.VariableView);

        var answers = new List<string>();

        foreach (var name in new[] { "A", "NOT_THERE" })
        {
            var refused = await Record.ExceptionAsync(() => SendAsAsync(userId, WithVariables(world.Space, "1.0.1", new AppVariableModel { Name = name })));

            refused.ShouldBeOfType<PermissionDeniedException>().Permission.ShouldBe(Permission.VariableView);
            answers.Add(refused.Message);
        }

        answers.Distinct().ShouldHaveSingleItem("the same answer whether it is there or not");

        await SendAsAsync(userId, WithVariables(world.Space, "1.0.1"));
    }

    [Theory]
    [InlineData(true, "by hand")]     // for this environment and the role: more specific
    [InlineData(false, "given")]      // for everywhere: less specific
    public async Task OneMadeByHandForARole_ReachesTheApp_InsteadOfTheOneGiven(bool forARole, string expected)
    {
        var space = await SetUpAsync();
        await PushAsync(space.SpaceId, DockerfileApp("one"), "1.0.0");
        await PushAsync(space.SpaceId, DockerfileApp("two"), "1.0.1");
        var variableSetId = (await ProjectAsync((await PublishWithAsync(space, "1.0.0")).ProjectId)).VariableSetId;

        await Run<IVariableDataProvider, IVariableScopeDataProvider>(async (variables, scopes) =>
        {
            var byHand = new Variable { Name = AppVariableNames.Name("A"), Value = "by hand", Type = VariableType.String };

            await variables.AddVariablesAsync(variableSetId, [byHand], CancellationToken.None);

            if (forARole) await scopes.AddVariableScopesAsync([new VariableScope { VariableId = byHand.Id, ScopeType = VariableScopeType.Environment, ScopeValue = space.EnvironmentId.ToString() }, new VariableScope { VariableId = byHand.Id, ScopeType = VariableScopeType.Role, ScopeValue = Role }], CancellationToken.None);
        });

        var release = await PublishWithAsync(space, "1.0.1", Give("A", "given", secret: false));

        (await ReleasedToAsync(release.ReleaseId, new VariableScopeContext { EnvironmentId = space.EnvironmentId, Roles = [Role] })).ShouldBe([$"A={expected}"]);
    }

    private Task SendAsAsync(int userId, PublishPackageCommand command) => Run<IMediator>(mediator => mediator.SendAsync<PublishPackageCommand, PublishPackageResponse>(command), b => b.RegisterInstance<ICurrentUser>(new Publisher(userId)).SingleInstance());

    private Task TakePermissionAwayAsync(string roleName, Permission permission)
    {
        return Run<IRepository, IUserRoleDataProvider>(async (repository, roles) =>
        {
            var role = await repository.QueryNoTracking<UserRole>(r => r.Name == roleName).SingleAsync();

            await roles.SetPermissionsAsync(role.Id, Enum.GetValues<Permission>().Where(p => p != Permission.AdministerSystem && p != permission).Select(p => p.ToString()).ToList());
        });
    }
}
