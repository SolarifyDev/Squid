using System.Linq;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.AiAgents.Contract;
using Squid.Message.Models.AiAgents;

namespace Squid.UnitTests.Services.AiAgents.Contract;

/// <summary>
/// The operation search: what an agent can never send is left out, best-effort permission filtering hides what the caller holds nowhere (a
/// permission waived for the caller's own resources does not count), the kind narrows, and ranking puts operation-id matches before summary
/// matches before path matches, the operation id breaking ties.
/// </summary>
public class OperationSearchTests
{
    private static readonly CatalogedOperation ListEnvironments = Operation("Environment_ListEnvironments", "List the environments of the current space.", "/api/v2/environments", AgentOperationFacts.ReadKind, ["EnvironmentView"]);
    private static readonly CatalogedOperation UpdateEnvironment = Operation("Environment_UpdateEnvironment", "Update an environment.", "/api/v2/environments/{id}", AgentOperationFacts.ChangeKind, ["EnvironmentEdit"]);
    private static readonly CatalogedOperation ListProjects = Operation("Project_ListProjects", "List the projects of the current space.", "/api/v2/projects", AgentOperationFacts.ReadKind, ["ProjectView"]);
    private static readonly CatalogedOperation DeployRelease = Operation("Deployment_CreateDeployment", "Deploy a release to an environment.", "/api/v2/deployments", AgentOperationFacts.ChangeKind, ["DeploymentCreate"]);
    private static readonly CatalogedOperation Protect = Operation("Environment_UpdateEnvironmentProtection", "Protect an environment.", "/api/v2/environments/{id}/protection", AgentOperationFacts.ChangeKind, [], humanOnly: true);
    private static readonly CatalogedOperation InstallScript = Operation("Machine_GenerateScript", "Generate an install script.", "/api/v2/machines/scripts", AgentOperationFacts.ChangeKind, [], planRequired: AgentOperationFacts.PlanNotAvailable);
    private static readonly CatalogedOperation Approve = Operation("Approval_Approve", "Approve a deployment.", "/api/v2/approvals", AgentOperationFacts.ChangeKind, [], interactiveOnly: true);
    private static readonly CatalogedOperation MyKeys = Operation("User_ListUserApiKeys", "List a user's API keys.", "/api/v2/users/{userId}/api-keys", AgentOperationFacts.ReadKind, ["UserView"], unlessSelf: true);

    private static readonly CatalogedOperation[] All = [ListEnvironments, UpdateEnvironment, ListProjects, DeployRelease, Protect, InstallScript, Approve, MyKeys];

    private static readonly HashSet<string> Everything = ["EnvironmentView", "EnvironmentEdit", "ProjectView", "DeploymentCreate", "UserView"];

    [Fact]
    public void WhatAnAgentCanNeverSend_IsLeftOut_WhateverItHolds()
    {
        var visible = Ids(OperationSearch.Visible(All, Everything, null));

        visible.ShouldNotContain(Protect.Operation.OperationId, "human-only");
        visible.ShouldNotContain(InstallScript.Operation.OperationId, "needs a plan it cannot have");
        visible.ShouldNotContain(Approve.Operation.OperationId, "interactive-session-only");
        visible.Count.ShouldBe(5);
    }

    [Theory]
    [InlineData(new[] { "EnvironmentView" }, new[] { "Environment_ListEnvironments", "User_ListUserApiKeys" })]
    [InlineData(new[] { "EnvironmentView", "EnvironmentEdit", "ProjectView" }, new[] { "Environment_ListEnvironments", "Environment_UpdateEnvironment", "Project_ListProjects", "User_ListUserApiKeys" })]
    [InlineData(new string[0], new[] { "User_ListUserApiKeys" })]   // waived for the caller's own resources: still reachable
    public void APermissionTheCallerHoldsNowhere_HidesTheOperation(string[] held, string[] expected)
    {
        Ids(OperationSearch.Visible(All, held.ToHashSet(), null)).Order(StringComparer.Ordinal).ShouldBe(expected);
    }

    [Theory]
    [InlineData("ReleaseCreate", true)]
    [InlineData("ProjectCreate", false)]   // which naming a project does not waive
    public void APermissionWaivedByNamingSomething_DoesNotHideTheOperation(string held, bool visible)
    {
        var publish = new CatalogedOperation(new AgentOperationDto { OperationId = "App_Publish", Kind = AgentOperationFacts.ChangeKind, Agent = new AgentOperationFactsDto { PlanRequired = AgentOperationFacts.PlanNever } },
            [new AgentPermissionDto { Name = "ProjectCreate", UnlessNamed = "projectId" }, new AgentPermissionDto { Name = "ReleaseCreate" }], false);

        OperationSearch.Visible([publish], new HashSet<string> { held }, null).Any().ShouldBe(visible);
    }

    [Theory]
    [InlineData(null, 5)]
    [InlineData("any", 5)]
    [InlineData("read", 3)]
    [InlineData("change", 2)]
    public void TheKind_NarrowsTheOperations(string kind, int expected)
    {
        var visible = OperationSearch.Visible(All, Everything, kind).ToList();

        visible.Count.ShouldBe(expected);

        if (kind is "read" or "change") visible.ShouldAllBe(o => o.Operation.Kind == kind);
    }

    [Fact]
    public void AnEmptyQuery_ListsEverythingByOperationId()
    {
        Ids(OperationSearch.Rank(All.Select(o => o.Operation), "  ")).ShouldBe(All.Select(o => o.Operation.OperationId).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AnOperationIdMatch_RanksAboveASummaryMatch_AboveAPathMatch()
    {
        var operations = new[] { Hit("Release_ListReleases", "List the releases.", "/api/v2/environments/releases"), Hit("Channel_GetChannel", "Get the environments of a channel.", "/api/v2/channels"), Hit("Environment_GetEnvironment", "Get one.", "/api/v2/things") };

        Ids(OperationSearch.Rank(operations, "environment")).ShouldBe(["Environment_GetEnvironment", "Channel_GetChannel", "Release_ListReleases"]);
    }

    [Fact]
    public void EveryTermAddsToTheScore_AndNonMatchesAreLeftOut()
    {
        var ranked = Ids(OperationSearch.Rank(All.Select(o => o.Operation), "update environment"));

        ranked[0].ShouldBe("Environment_UpdateEnvironment");
        ranked.ShouldNotContain("Project_ListProjects");
        ranked.ShouldNotContain("User_ListUserApiKeys");
    }

    [Theory]
    [InlineData("environments", "Environment_ListEnvironments")]   // plural finds singular
    [InlineData("env", "Environment_ListEnvironments")]            // a prefix of three letters or more
    [InlineData("DEPLOY", "Deployment_CreateDeployment")]           // case does not matter
    public void Terms_MatchWordsPartially(string query, string expected)
    {
        Ids(OperationSearch.Rank(All.Select(o => o.Operation), query)).ShouldContain(expected);
    }

    // Only an empty query lists everything; one with no word in it is a query that matches nothing.
    [Theory]
    [InlineData("?!")]
    [InlineData("—")]
    [InlineData("環境")]
    public void AQueryWithoutAWord_MatchesNothing(string query)
    {
        OperationSearch.Rank(All.Select(o => o.Operation), query).ShouldBeEmpty();
    }

    [Fact]
    public void AShortTerm_NeverMatchesPartOfAWord()
    {
        OperationSearch.Rank(All.Select(o => o.Operation), "en").ShouldBeEmpty();
    }

    [Fact]
    public void TiesAreBrokenByOperationId()
    {
        var operations = new[] { Hit("B_Get", "Get a thing.", "/b"), Hit("A_Get", "Get a thing.", "/a") };

        Ids(OperationSearch.Rank(operations, "thing")).ShouldBe(["A_Get", "B_Get"]);
    }

    private static List<string> Ids(IEnumerable<CatalogedOperation> operations) => operations.Select(o => o.Operation.OperationId).ToList();

    private static List<string> Ids(IEnumerable<AgentOperationDto> operations) => operations.Select(o => o.OperationId).ToList();

    private static AgentOperationDto Hit(string id, string summary, string path) => new() { OperationId = id, Summary = summary, Path = path, Kind = AgentOperationFacts.ReadKind, Agent = new AgentOperationFactsDto { PlanRequired = AgentOperationFacts.PlanNever } };

    private static CatalogedOperation Operation(string id, string summary, string path, string kind, string[] permissions, bool humanOnly = false, string planRequired = AgentOperationFacts.PlanNever, bool interactiveOnly = false, bool unlessSelf = false)
    {
        var operation = new AgentOperationDto { OperationId = id, Summary = summary, Path = path, Kind = kind, Agent = new AgentOperationFactsDto { HumanOnly = humanOnly, PlanRequired = planRequired } };

        return new CatalogedOperation(operation, permissions.Select(p => new AgentPermissionDto { Name = p, Scope = "Mixed", UnlessSelf = unlessSelf }).ToList(), interactiveOnly);
    }
}
