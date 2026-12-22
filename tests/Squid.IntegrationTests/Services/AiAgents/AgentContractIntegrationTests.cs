using System.Security.Claims;
using System.Text.Json;
using Mediator.Net.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.AiAgents.Contract;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Teams;
using Squid.Message.Commands.AiAgents;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Enums.Account;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Models.AiAgents;
using Squid.Message.Requests.AiAgents;

namespace Squid.IntegrationTests.Services.AiAgents;

/// <summary>
/// The agent contract reads in the real Mediator pipe against real Postgres: the caller's spaces come from real team memberships (direct, or
/// through a system-level role), each with the agent policy stored for it; the caller's key and its kind are read off its identity, as audit events read them; the search hides
/// operations needing a permission no role of the caller grants anywhere (a system administrator sees them all). The three reads are
/// server-level, so an AI agent gets them in a ReadOnly or Disabled space alike. The operation table is a fixture standing in for the API's
/// route table (the E2E suite drives the real one).
/// </summary>
public class AgentContractIntegrationTests : IntegrationTestBase<AgentContractIntegrationTests>
{
    private const int Member = 4711;
    private const int Administrator = 4712;
    private const int AgentKeyId = 901;

    public AgentContractIntegrationTests() : base("AgentContract", "squid_it_agent_contract", Register)
    {
    }

    private static void Register(ContainerBuilder builder) => builder.RegisterInstance(new FixtureCatalog()).As<IOperationCatalog>().SingleInstance();

    public enum Caller
    {
        Session,
        AiAgentKey
    }

    // ── Context ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task TheContext_ListsTheSpacesTheCallerIsIn_WithEachOnesPolicy_AndTheHeaderSpaceAsDefault()
    {
        var keyId = await SeedAsync();
        await SetPolicyAsync(2, AgentAccess.ReadOnly, MediumRiskMode.Direct);

        var context = (await RequestAsync<GetAgentContextRequest, GetAgentContextResponse>(Member, Caller.AiAgentKey, keyId, 2, new GetAgentContextRequest())).Data;

        context.AgentContractVersion.ShouldBe(AgentContextDto.CurrentContractVersion);
        context.ServerVersion.ShouldNotBeNullOrWhiteSpace();
        context.Spaces.Select(s => s.Id).ShouldBe([1, 2], "a member of spaces 1 and 2, not of 3");
        context.Spaces[0].Policy.AgentAccess.ShouldBe(AgentAccess.Enabled);
        context.Spaces[0].Policy.IsDefault.ShouldBeTrue();
        context.Spaces[1].Policy.AgentAccess.ShouldBe(AgentAccess.ReadOnly);
        context.Spaces[1].Policy.MediumRiskMode.ShouldBe(MediumRiskMode.Direct);
        context.Spaces[1].Name.ShouldBe("Space 2");
        context.DefaultSpaceId.ShouldBe(2);
        context.Caller.UserId.ShouldBe(Member);
        context.Caller.ApiKeyId.ShouldBe(keyId);
        context.Caller.ApiKeyKind.ShouldBe(ApiKeyKind.AiAgent, "read off the key's identity, as the origin is");
        context.Caller.Origin.ShouldBe(CallerOrigin.AiAgentKey);
    }

    [Fact]
    public async Task ASessionsContext_HasNoKey_AndIsNotAnAgentsCall()
    {
        await SeedAsync();

        var context = (await RequestAsync<GetAgentContextRequest, GetAgentContextResponse>(Member, Caller.Session, null, null, new GetAgentContextRequest())).Data;

        context.Caller.ApiKeyId.ShouldBeNull();
        context.Caller.ApiKeyKind.ShouldBeNull();
        context.Caller.Origin.ShouldBe(CallerOrigin.None);
        context.DefaultSpaceId.ShouldBeNull("no X-Space-Id header");
    }

    [Fact]
    public async Task AHeaderNamingASpaceTheCallerIsNotIn_IsNoDefault()
    {
        var keyId = await SeedAsync();

        var context = (await RequestAsync<GetAgentContextRequest, GetAgentContextResponse>(Member, Caller.AiAgentKey, keyId, 3, new GetAgentContextRequest())).Data;

        context.DefaultSpaceId.ShouldBeNull();
        context.Spaces.Select(s => s.Id).ShouldNotContain(3);
    }

    [Fact]
    public async Task AnAdministratorsContext_ListsEverySpace_ThroughItsSystemLevelRole()
    {
        await SeedAsync();

        var context = (await RequestAsync<GetAgentContextRequest, GetAgentContextResponse>(Administrator, Caller.Session, null, null, new GetAgentContextRequest())).Data;

        context.Spaces.Select(s => s.Id).ShouldBe([1, 2, 3]);
    }

    // The batch membership the context reads agrees, space by space, with the one the X-Space-Id gate asks.
    [Theory]
    [InlineData(Member)]
    [InlineData(Administrator)]
    [InlineData(4799)]
    public async Task BatchMembership_AgreesWithTheGatesOneSpaceAnswer(int userId)
    {
        await SeedAsync();
        int[] spaces = [1, 2, 3];

        var batch = await Run<ISpaceMembershipResolver, IReadOnlySet<int>>(r => r.GetMemberSpaceIdsAsync(userId, spaces));
        var oneByOne = new List<int>();

        foreach (var id in spaces)
        {
            if (await Run<ISpaceMembershipResolver, bool>(r => r.IsMemberAsync(userId, id))) oneByOne.Add(id);
        }

        batch.Order().ShouldBe(oneByOne);
    }

    [Fact]
    public async Task ManyPolicies_AreEachSpacesOwnOrTheDefaults_AndTheStrictestIsUnchanged()
    {
        await SeedAsync();
        await SetPolicyAsync(2, AgentAccess.Disabled, MediumRiskMode.Direct);

        var many = await Run<ISpaceAgentPolicyService, IReadOnlyList<SpaceAgentPolicyDto>>(p => p.GetManyAsync([3, 2, 1, 2, 0], default));
        var strictest = await Run<ISpaceAgentPolicyService, SpaceAgentPolicyDto>(p => p.GetStrictestAsync([1, 2], default));

        many.Select(p => (p.SpaceId, p.AgentAccess, p.IsDefault)).ShouldBe([(1, AgentAccess.Enabled, true), (2, AgentAccess.Disabled, false), (3, AgentAccess.Enabled, true)]);
        strictest.AgentAccess.ShouldBe(AgentAccess.Disabled);
    }

    // ── Search ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task TheSearch_HidesWhatNeedsAPermissionTheCallerHoldsNowhere_AndWhatAgentsCanNeverSend()
    {
        var keyId = await SeedAsync();

        var page = (await RequestAsync<SearchOperationsRequest, SearchOperationsResponse>(Member, Caller.AiAgentKey, keyId, 1, new SearchOperationsRequest())).Data;

        page.Items.Select(o => o.OperationId).ShouldBe(["Environment_List", "Project_List", "User_Me"], "EnvironmentView is held in space 1 and ProjectView in space 2; DeploymentCreate nowhere; the human-only one never");
        page.TotalCount.ShouldBe(3);
    }

    [Fact]
    public async Task AnAdministratorsSearch_SeesEveryOperationAnAgentCanSend()
    {
        await SeedAsync();

        var page = (await RequestAsync<SearchOperationsRequest, SearchOperationsResponse>(Administrator, Caller.Session, null, null, new SearchOperationsRequest())).Data;

        page.Items.Select(o => o.OperationId).ShouldBe(["Deployment_Create", "Environment_List", "Project_List", "User_Me"]);
    }

    [Fact]
    public async Task TheSearch_RanksNarrowsAndPages()
    {
        var keyId = await SeedAsync();

        var ranked = (await RequestAsync<SearchOperationsRequest, SearchOperationsResponse>(Member, Caller.AiAgentKey, keyId, 1, new SearchOperationsRequest { Query = "projects", Kind = "read" })).Data;
        var paged = (await RequestAsync<SearchOperationsRequest, SearchOperationsResponse>(Member, Caller.AiAgentKey, keyId, 1, new SearchOperationsRequest { Skip = 1, Take = 1 })).Data;

        ranked.Items.Select(o => o.OperationId).ShouldBe(["Project_List"]);
        paged.Items.Select(o => o.OperationId).ShouldBe(["Project_List"]);
        paged.TotalCount.ShouldBe(3);
    }

    [Fact]
    public async Task AnUnknownKind_IsRefusedByValidation()
    {
        var keyId = await SeedAsync();

        var refused = await Should.ThrowAsync<FluentValidation.ValidationException>(() => RequestAsync<SearchOperationsRequest, SearchOperationsResponse>(Member, Caller.AiAgentKey, keyId, 1, new SearchOperationsRequest { Kind = "write" }));

        refused.Errors.ShouldContain(e => e.PropertyName == nameof(SearchOperationsRequest.Kind));
    }

    // ── Describe and the gate ───────────────────────────────────────────────

    [Fact]
    public async Task TheDescription_OfAKnownOperation_IsTheCatalogs_AndOfAnUnknownOneIsNothing()
    {
        var keyId = await SeedAsync();

        var known = (await RequestAsync<DescribeOperationRequest, DescribeOperationResponse>(Member, Caller.AiAgentKey, keyId, 1, new DescribeOperationRequest { OperationId = "Environment_List" })).Data;
        var unknown = (await RequestAsync<DescribeOperationRequest, DescribeOperationResponse>(Member, Caller.AiAgentKey, keyId, 1, new DescribeOperationRequest { OperationId = "Nope_Nothing" })).Data;

        known.Operation.OperationId.ShouldBe("Environment_List");
        unknown.ShouldBeNull();
    }

    // The contract is server-level: an agent reads it in a ReadOnly or a Disabled space alike, so it can learn which spaces it may work in.
    [Theory]
    [InlineData(AgentAccess.ReadOnly)]
    [InlineData(AgentAccess.Disabled)]
    public async Task AnAgent_ReadsTheContract_WhateverThePolicyOfTheSpaceItNames(AgentAccess access)
    {
        var keyId = await SeedAsync();
        await SetPolicyAsync(1, access, MediumRiskMode.Plan);

        var context = await RequestAsync<GetAgentContextRequest, GetAgentContextResponse>(Member, Caller.AiAgentKey, keyId, 1, new GetAgentContextRequest());
        var search = await RequestAsync<SearchOperationsRequest, SearchOperationsResponse>(Member, Caller.AiAgentKey, keyId, 1, new SearchOperationsRequest());
        var describe = await RequestAsync<DescribeOperationRequest, DescribeOperationResponse>(Member, Caller.AiAgentKey, keyId, 1, new DescribeOperationRequest { OperationId = "Project_List" });

        context.Data.Spaces.Single(s => s.Id == 1).Policy.AgentAccess.ShouldBe(access);
        search.Data.Items.ShouldNotBeEmpty();
        describe.Data.ShouldNotBeNull();
    }

    [Fact]
    public void TheContractMessages_AreServerLevel_ForTheGate()
    {
        AgentSpaceRule.IsSpaceLevel(typeof(GetAgentContextRequest)).ShouldBeFalse();
        AgentSpaceRule.IsSpaceLevel(typeof(SearchOperationsRequest)).ShouldBeFalse();
        AgentSpaceRule.IsSpaceLevel(typeof(DescribeOperationRequest)).ShouldBeFalse();
    }

    // ── Seed ────────────────────────────────────────────────────────────────

    /// <summary>Spaces 1–3; the member holds EnvironmentView in space 1 and ProjectView in space 2, nothing in 3; the administrator holds AdministerSystem at system level. Returns the id the member's AI-agent key identity carries.</summary>
    private async Task<int> SeedAsync()
    {
        await Run<SquidDbContext>(async db =>
        {
            await db.Set<Space>().ExecuteDeleteAsync();

            foreach (var id in new[] { 1, 2, 3 }) db.Set<Space>().Add(new Space { Id = id, Name = $"Space {id}", Slug = $"space-{id}", IsDefault = id == 1 });

            await db.SaveChangesAsync();
        });

        await GrantAsync(Member, 1, Permission.EnvironmentView);
        await GrantAsync(Member, 2, Permission.ProjectView);
        await GrantAsync(Administrator, null, Permission.AdministerSystem);

        return AgentKeyId;
    }

    private Task GrantAsync(int userId, int? spaceId, Permission permission) => Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>(async (teams, roles, scopedRoles) =>
    {
        var role = new UserRole { Name = $"contract-{userId}-{spaceId}-{permission}", IsBuiltIn = false };
        await roles.AddAsync(role);
        await roles.SetPermissionsAsync(role.Id, [permission.ToString()]);

        var team = new Team { Name = $"contract-team-{userId}-{spaceId}", SpaceId = spaceId ?? 0 };
        await teams.AddAsync(team);
        await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = userId });
        await scopedRoles.AddAsync(new ScopedUserRole { TeamId = team.Id, UserRoleId = role.Id, SpaceId = spaceId });
    });

    private Task SetPolicyAsync(int spaceId, AgentAccess access, MediumRiskMode mode) => Run<IMediator>(mediator => mediator.SendAsync<UpdateSpaceAgentPolicyCommand, UpdateSpaceAgentPolicyResponse>(new UpdateSpaceAgentPolicyCommand { SpaceId = spaceId, AgentAccess = access, MediumRiskMode = mode }), b => b.RegisterInstance(new InternalUser()).As<ICurrentUser>());

    // ── Calls ───────────────────────────────────────────────────────────────

    /// <summary>Sends <paramref name="message"/> in a scope of its own, inside an HTTP request of <paramref name="userId"/> made with <paramref name="caller"/>'s credential and the given X-Space-Id.</summary>
    private async Task<TResponse> RequestAsync<TMessage, TResponse>(int userId, Caller caller, int? keyId, int? spaceHeader, TMessage message) where TMessage : class, IRequest where TResponse : class, IResponse
    {
        var accessor = CurrentScope.Resolve<IHttpContextAccessor>();

        accessor.HttpContext = Request(userId, caller, keyId, spaceHeader);

        try
        {
            return await Run<IMediator, TResponse>(mediator => mediator.RequestAsync<TMessage, TResponse>(message), b => b.RegisterInstance(new Person(userId)).As<ICurrentUser>());
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    private static DefaultHttpContext Request(int userId, Caller caller, int? keyId, int? spaceHeader)
    {
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(Identity(userId, caller, keyId)) };

        if (spaceHeader != null) http.Request.Headers["X-Space-Id"] = spaceHeader.ToString();

        return http;
    }

    private static ClaimsIdentity Identity(int userId, Caller caller, int? keyId) => caller == Caller.Session
        ? new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString())], AuthenticationSchemeConstants.JwtSessionAuthenticationType)
        : new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, userId.ToString()), new Claim(SquidClaimTypes.ApiKeyId, keyId!.Value.ToString()), new Claim(SquidClaimTypes.ApiKeyKind, nameof(ApiKeyKind.AiAgent))], AuthenticationSchemeConstants.ApiKeyAuthenticationScheme);

    private sealed class Person(int id) : ICurrentUser
    {
        public int? Id => id;
        public string Name => $"contract-user-{id}";
        public bool IsInternal => false;
    }

    /// <summary>Stands in for the API's route table: reads needing EnvironmentView, ProjectView or UserView (waived for the caller's own), a change needing DeploymentCreate, and a human-only change.</summary>
    private sealed class FixtureCatalog : IOperationCatalog
    {
        public IReadOnlyList<CatalogedOperation> Operations { get; } =
        [
            Operation("Environment_List", "List the environments.", AgentOperationFacts.ReadKind, "EnvironmentView"),
            Operation("Project_List", "List the projects.", AgentOperationFacts.ReadKind, "ProjectView"),
            Operation("Deployment_Create", "Deploy a release.", AgentOperationFacts.ChangeKind, "DeploymentCreate"),
            Operation("User_Me", "Get the caller's own user.", AgentOperationFacts.ReadKind, "UserView", unlessSelf: true),
            Operation("Environment_Protect", "Protect an environment.", AgentOperationFacts.ChangeKind, "EnvironmentEdit", humanOnly: true)
        ];

        public AgentOperationDescriptionDto Describe(string operationId) => Operations.FirstOrDefault(o => o.Operation.OperationId == operationId) is { } found ? new AgentOperationDescriptionDto { Operation = found.Operation, InputSchema = JsonSerializer.SerializeToElement(new { type = "object" }) } : null;

        private static CatalogedOperation Operation(string id, string summary, string kind, string permission, bool unlessSelf = false, bool humanOnly = false) => new(new AgentOperationDto { OperationId = id, Summary = summary, Path = "/api/v2/" + id.ToLowerInvariant(), Kind = kind, Agent = new AgentOperationFactsDto { HumanOnly = humanOnly, PlanRequired = AgentOperationFacts.PlanNever } }, [new AgentPermissionDto { Name = permission, Scope = "Mixed", UnlessSelf = unlessSelf }], false);
    }
}
