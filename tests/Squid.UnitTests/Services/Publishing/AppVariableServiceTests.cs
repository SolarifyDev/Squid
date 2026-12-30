using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Publishing.AppVariables;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing;

/// <summary>What a publish request does to an app's variables: decided against what is stored, without writing, and only for somebody who may change them.</summary>
public partial class AppVariableServiceTests
{
    private const int SpaceId = 3;
    private const int EnvironmentId = 5;
    private const int UserId = 77;

    private static readonly Project App = new() { Id = 7, SpaceId = SpaceId, ProjectGroupId = 8, VariableSetId = 70 };

    private readonly Mock<IAppVariableDataProvider> _data = new();
    private readonly Mock<IResourceScopeGuard> _scope = new();
    private readonly Mock<IAuthorizationService> _authorization = new();
    private readonly Mock<ICurrentUser> _user = new();
    private readonly List<PermissionCheckRequest> _asked = [];
    private readonly List<StoredAppVariable> _stored = [];
    private bool _mayEdit = true;
    private bool _maySee = true;

    public AppVariableServiceTests()
    {
        _user.Setup(u => u.Id).Returns(UserId);
        _data.Setup(d => d.GetAsync(70, It.IsAny<CancellationToken>())).ReturnsAsync(() => _stored);
        _authorization.Setup(a => a.CheckPermissionAsync(It.IsAny<PermissionCheckRequest>(), It.IsAny<CancellationToken>())).Callback<PermissionCheckRequest, CancellationToken>((r, _) => _asked.Add(r)).ReturnsAsync((PermissionCheckRequest r, CancellationToken _) => (r.Permission == Permission.VariableView ? _maySee : _mayEdit) ? PermissionCheckResult.Authorized() : PermissionCheckResult.Denied("no"));
    }

    private Task<AppVariablePlan> PlanAsync(params AppVariableModel[] given) => PlanAsync(App, given);

    private Task<AppVariablePlan> PlanAsync(Project project, params AppVariableModel[] given) => new AppVariableService(_data.Object, _scope.Object, _authorization.Object, _user.Object).PlanAsync(project, SpaceId, new PublishTarget(EnvironmentId, 9), given, CancellationToken.None);

    private void Stored(string name, string value, bool secret, params int[] environments) => _stored.Add(new StoredAppVariable(_stored.Count + 1, name, secret, value, 0, environments.Select(e => (VariableScopeType.Environment, e.ToString())).ToList()));

    private async Task<PlannedAppVariable> OnlyAsync(params AppVariableModel[] given) => (await PlanAsync(given)).Variables.Single();

    [Fact]
    public async Task AVariable_IsASecret_UnlessTheRequestSaysItIsNot()
    {
        (await OnlyAsync(new AppVariableModel { Name = "A", Value = "x" })).ShouldBe(new PlannedAppVariable("A", AppVariableChange.Set, true, "x"));
        (await OnlyAsync(new AppVariableModel { Name = "A", Value = "", IsSensitive = false })).ShouldBe(new PlannedAppVariable("A", AppVariableChange.Set, false, ""));
    }

    [Fact]
    public async Task ASecretThatEqualsTheStoredOne_IsStillAChange_SoAGuessLearnsNothing()
    {
        Stored("A", "hunter2", true, EnvironmentId);

        (await OnlyAsync(new AppVariableModel { Name = "A", Value = "hunter2" })).Change.ShouldBe(AppVariableChange.Set);
        (await OnlyAsync(new AppVariableModel { Name = "A", Value = "other" })).Change.ShouldBe(AppVariableChange.Set);
    }

    [Theory]
    [InlineData("A", "same", false, AppVariableChange.Keep)]
    [InlineData("A", "other", false, AppVariableChange.Set)]
    [InlineData("A", "same", true, AppVariableChange.Set)]      // it becomes a secret
    [InlineData("a", "same", false, AppVariableChange.Set)]     // the app reads another name
    public async Task APlainValue_IsAChange_OnlyWhenSomethingDiffers(string name, string value, bool secret, AppVariableChange expected)
    {
        Stored("A", "same", false, EnvironmentId);

        (await OnlyAsync(new AppVariableModel { Name = name, Value = value, IsSensitive = secret })).Change.ShouldBe(expected);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("********", true)]
    [InlineData("***SENSITIVE***", true)]
    [InlineData("********", false)]    // the mask of a secret never replaces it
    public async Task NoValue_OrTheMaskOfOne_KeepsTheStoredOne(string value, bool secret)
    {
        Stored("A", "hunter2", true, EnvironmentId);

        (await OnlyAsync(new AppVariableModel { Name = "A", Value = value, IsSensitive = secret })).ShouldBe(new PlannedAppVariable("A", AppVariableChange.Keep, true, null));
        _asked.Select(a => a.Permission).ShouldBe([Permission.VariableView], "nothing changes, so only seeing them is asked");
    }

    [Fact]
    public async Task NoValue_ForAVariableThatHasNone_IsRefused()
    {
        Stored("A", "x", true, EnvironmentId + 1);

        (await Should.ThrowAsync<RecipeInputInvalidException>(() => PlanAsync(new AppVariableModel { Name = "A" }))).Message.ShouldContain("'A' has no value yet");
    }

    [Fact]
    public async Task ARandomSecret_IsMadeOnce_AndEachIsAnother()
    {
        var first = await OnlyAsync(new AppVariableModel { Name = "SECRET_KEY", Generate = true, IsSensitive = false });
        var second = await OnlyAsync(new AppVariableModel { Name = "SECRET_KEY", Generate = true });

        (first.Change, first.IsSensitive).ShouldBe((AppVariableChange.Generate, true));
        first.Value.ShouldMatch("^[0-9a-f]{64}$");
        second.Value.ShouldNotBe(first.Value);

        Stored("SECRET_KEY", "kept", true, EnvironmentId);

        (await OnlyAsync(new AppVariableModel { Name = "SECRET_KEY", Generate = true })).Change.ShouldBe(AppVariableChange.Keep);
    }

    [Fact]
    public async Task Removing_TakesAwayWhatPublishingKeepsForTheEnvironment_AndNothingElse()
    {
        Stored("MINE", "x", true, EnvironmentId);
        Stored("ELSEWHERE", "x", true, EnvironmentId + 1);
        Stored("SHARED", "x", true);

        (await OnlyAsync(new AppVariableModel { Name = "MINE", Remove = true })).Change.ShouldBe(AppVariableChange.Remove);
        (await OnlyAsync(new AppVariableModel { Name = "ELSEWHERE", Remove = true })).Change.ShouldBe(AppVariableChange.Keep);
        (await OnlyAsync(new AppVariableModel { Name = "NOWHERE", Remove = true })).Change.ShouldBe(AppVariableChange.Keep);
        (await Should.ThrowAsync<RecipeInputInvalidException>(() => PlanAsync(new AppVariableModel { Name = "SHARED", Remove = true }))).Message.ShouldContain("Variables page");
    }

    [Fact]
    public async Task AVariableSomebodyMadeForMoreThanThisEnvironment_IsSaid()
    {
        Stored("ELSEWHERE", "x", true, EnvironmentId + 1);
        Stored("SHARED", "x", true);
        Stored("BOTH", "x", true, EnvironmentId, EnvironmentId + 1);
        Stored("BOTH", "x", true, EnvironmentId);
        Stored("MINE", "x", true, EnvironmentId);

        var plan = await PlanAsync(new[] { "ELSEWHERE", "SHARED", "BOTH", "MINE", "NEW" }.Select(n => new AppVariableModel { Name = n, Value = "y" }).ToArray());

        plan.Variables.Where(v => v.AlsoOnVariablesPage).Select(v => v.Name).ShouldBe(["SHARED", "BOTH"]);
    }

    [Fact]
    public async Task ThePlan_SaysWhetherTheAppHasVariables_HereAndAnywhere()
    {
        await Expect(false, false);
        await Expect(true, true, new AppVariableModel { Name = "A", Value = "x" });

        Stored("ELSEWHERE", "x", true, EnvironmentId + 1);

        await Expect(true, false);

        Stored("MINE", "x", true, EnvironmentId);

        await Expect(true, true);
        await Expect(true, false, new AppVariableModel { Name = "mine", Remove = true });

        Stored("SHARED", "x", true);

        await Expect(true, true, new AppVariableModel { Name = "MINE", Remove = true });

        async Task Expect(bool any, bool here, params AppVariableModel[] given)
        {
            var plan = await PlanAsync(given);

            (plan.HasAny, plan.HasAnyInEnvironment).ShouldBe((any, here));
        }
    }

    // ── What is refused ─────────────────────────────────────────────────────

    public static TheoryData<AppVariableModel, string> Malformed() => new()
    {
        { null, "a name has" },
        { new AppVariableModel { Name = null, Value = "x" }, "a name has" },
        { new AppVariableModel { Name = "", Value = "x" }, "a name has" },
        { new AppVariableModel { Name = "A B", Value = "x" }, "a name has" },
        { new AppVariableModel { Name = "A=B", Value = "x" }, "a name has" },
        { new AppVariableModel { Name = "A\nB", Value = "x" }, "a name has" },
        { new AppVariableModel { Name = "#A", Value = "x" }, "a name has" },
        { new AppVariableModel { Name = "A\u202eB", Value = "x" }, "a name has" },
        { new AppVariableModel { Name = new string('A', AppVariableService.MaxNameLength + 1), Value = "x" }, "a name has" },
        { new AppVariableModel { Name = "A", Value = "x", Remove = true }, "only one of these" },
        { new AppVariableModel { Name = "A", Value = "x", Generate = true }, "only one of these" },
        { new AppVariableModel { Name = "A", Remove = true, Generate = true }, "only one of these" },
        { new AppVariableModel { Name = "A", Value = "hunter2\0" }, "null character" },
        { new AppVariableModel { Name = "A", Value = new string('é', AppVariableService.MaxValueBytes / 2 + 1) }, "longer than" },
        { new AppVariableModel { Name = "PATH", Value = "hunter2\nb" }, "Rename it, or put its value on one line" },
        { new AppVariableModel { Name = "docker_config", Value = "hunter2\nb" }, "Rename it, or put its value on one line" },
        { new AppVariableModel { Name = "KEY-OF.TWO", Value = "hunter2\nb" }, "letters, digits and underscores" }
    };

    [Theory]
    [MemberData(nameof(Malformed))]
    public async Task AMalformedVariable_IsRefused_WithoutItsValue(AppVariableModel variable, string reason)
    {
        var refused = await Should.ThrowAsync<RecipeInputInvalidException>(() => PlanAsync(variable));

        refused.Input.ShouldBe("variables");
        refused.Message.ShouldContain(reason);
        refused.Message.ShouldNotContain("hunter2");
    }

    [Theory]
    [InlineData("PATH", "/app/bin")]
    [InlineData("ConnectionStrings:Default", "Host=db")]
    [InlineData("PRIVATE_KEY", "two\nlines")]
    public async Task ANameThatOnlyTheDockerCommandMinds_IsAccepted_WhereItNeverSeesIt(string name, string value) => (await OnlyAsync(new AppVariableModel { Name = name, Value = value })).Change.ShouldBe(AppVariableChange.Set);

    [Fact]
    public async Task TheLongestNameAndValue_AreAccepted()
    {
        AppVariableNames.Name(new string('A', AppVariableService.MaxNameLength)).Length.ShouldBeLessThanOrEqualTo(200, "the column holds 200 characters");

        (await OnlyAsync(new AppVariableModel { Name = new string('A', AppVariableService.MaxNameLength), Value = new string('x', AppVariableService.MaxValueBytes) })).Change.ShouldBe(AppVariableChange.Set);
    }

    [Fact]
    public async Task OneNameTwice_OrTooMany_AreRefused()
    {
        (await Should.ThrowAsync<RecipeInputInvalidException>(() => PlanAsync(new AppVariableModel { Name = "A", Value = "1" }, new AppVariableModel { Name = "a", Value = "2" }))).Message.ShouldContain("given twice");

        var many = Enumerable.Range(0, AppVariableService.MaxVariables + 1).Select(i => new AppVariableModel { Name = $"A{i}", Value = "x" }).ToArray();

        (await Should.ThrowAsync<RecipeInputInvalidException>(() => PlanAsync(many))).Message.ShouldContain("at most 200");
        (await PlanAsync(many.Skip(1).ToArray())).Variables.Count.ShouldBe(AppVariableService.MaxVariables);
    }

    // ── Who may ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChange_NeedsThePermissionToEditTheProjectsVariables(bool existing)
    {
        _mayEdit = false;

        var refused = await Should.ThrowAsync<PermissionDeniedException>(() => PlanAsync(existing ? App : null, new AppVariableModel { Name = "A", Value = "hunter2" }));

        refused.Permission.ShouldBe(Permission.VariableEdit);
        refused.Message.ShouldContain("Publish without them");
        refused.Message.ShouldNotContain("hunter2");

        var asked = _asked.Last();

        _asked.Select(a => a.Permission).ShouldBe(existing ? [Permission.VariableView, Permission.VariableEdit] : [Permission.VariableEdit], "a new app has none to see");

        (asked.UserId, asked.Permission, asked.SpaceId).ShouldBe((UserId, Permission.VariableEdit, SpaceId));
        asked.Targets.ShouldBe([existing ? new ResourceScopeTarget(7, 8, EnvironmentId) : new ResourceScopeTarget(null, 9, EnvironmentId)]);
    }

    [Fact]
    public async Task WhoMayOnlyPublish_KeepsTheVariables()
    {
        _mayEdit = false;
        Stored("A", "x", true, EnvironmentId);

        (await PlanAsync()).HasAnyInEnvironment.ShouldBeTrue();
        (await PlanAsync(new AppVariableModel { Name = "A" })).ChangesAnything.ShouldBeFalse();
        await Should.ThrowAsync<PermissionDeniedException>(() => PlanAsync(new AppVariableModel { Name = "A", Remove = true }));
    }

    [Theory]
    [InlineData(false, false)]    // would say "keep", or "has no value yet"
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task NamingAVariable_NeedsThePermissionToSeeThem_BeforeAnyIsRead(bool remove, bool generate)
    {
        _maySee = false;
        Stored("A", "x", true, EnvironmentId);

        var answers = new List<string>();

        foreach (var name in new[] { "A", "NOT_THERE" })
        {
            var refused = await Should.ThrowAsync<PermissionDeniedException>(() => PlanAsync(new AppVariableModel { Name = name, Remove = remove, Generate = generate }));

            refused.Permission.ShouldBe(Permission.VariableView);
            answers.Add(refused.Message);
        }

        answers.Distinct().ShouldHaveSingleItem("the same answer whether it is there or not");

        _data.Verify(d => d.GetAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _asked.ShouldAllBe(a => a.UserId == UserId && a.SpaceId == SpaceId && a.Targets.Single() == new ResourceScopeTarget(7, 8, EnvironmentId));

        (await PlanAsync()).HasAnyInEnvironment.ShouldBeTrue("a request that names none stays as it was");
    }

    [Fact]
    public async Task SomebodyUnknown_ChangesNothing_AndSquidItselfMay()
    {
        _user.Setup(u => u.Id).Returns((int?)null);

        await Should.ThrowAsync<PermissionDeniedException>(() => PlanAsync(new AppVariableModel { Name = "A", Value = "x" }));

        _user.Setup(u => u.IsInternal).Returns(true);

        (await PlanAsync(new AppVariableModel { Name = "A", Value = "x" })).ChangesAnything.ShouldBeTrue();
    }

    [Fact]
    public async Task AProjectOutOfTheCallersScope_IsRefused_BeforeItsVariablesAreRead()
    {
        _scope.Setup(s => s.EnsureAsync(SpaceId, It.IsAny<IReadOnlyCollection<ResourceScopeTarget>>(), It.IsAny<CancellationToken>())).ThrowsAsync(new PermissionDeniedException(Permission.ProjectView, "out of scope"));

        await Should.ThrowAsync<PermissionDeniedException>(() => PlanAsync());

        _data.Verify(d => d.GetAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(AppVariableChange.Keep, false)]
    [InlineData(AppVariableChange.Set, true)]
    public async Task OnlyAPlanThatChangesSomething_TakesTheLock(AppVariableChange change, bool written)
    {
        var plan = new AppVariablePlan { Variables = [new PlannedAppVariable("A", change, true, "x")] };
        _data.Setup(d => d.ApplyAsync(70, EnvironmentId, plan.Variables, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        (await new AppVariableService(_data.Object, _scope.Object, _authorization.Object, _user.Object).ApplyAsync(70, EnvironmentId, plan, CancellationToken.None)).ShouldBe(written);

        _data.Verify(d => d.ApplyAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<PlannedAppVariable>>(), It.IsAny<CancellationToken>()), Times.Exactly(written ? 1 : 0));
    }
}
