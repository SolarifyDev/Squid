using System.Security.Claims;
using System.Text.Json;
using Mediator.Net.Contracts;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Teams;
using Squid.Core.Settings.Authentication;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Plans;
using Squid.Message.Commands.AiAgents;
using Squid.Message.Commands.Deployments.Channel;
using Squid.Message.Commands.Deployments.LifeCycle;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Commands.Deployments.Variable;
using Squid.Message.Commands.Machine;
using Squid.Message.Commands.Spaces;
using Squid.Message.Commands.Teams;
using Squid.Message.Models.Deployments.LifeCycle;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Models.Deployments.Variable;
using Squid.Message.Requests.Machines;
using Squid.Message.Commands.Deployments.ServerTask;
using Squid.Message.Requests.Deployments.ServerTask;
using Squid.Message.Commands.Deployments.Environment;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Enums.Account;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Events;
using Squid.Message.Requests.AiAgents;
using Squid.Message.Requests.Deployments.Environment;

namespace Squid.IntegrationTests.Services.AiAgents;

/// <summary>
/// The space agent policy and the AI-agent risk gate in the real Mediator pipe against real Postgres. The policy defaults when a space sets
/// nothing, is stored and read back, and records each change once. Inside an ambient HTTP request (an AI-agent key, a User key, a Bootstrap key
/// or a session, optionally carrying an Idempotency-Key), an AI agent's direct change is allowed or refused as the space's policy and the
/// change's risk decide; a refusal writes nothing and reserves no idempotency key. Any other caller sends the same calls exactly as before.
/// Every credential belongs to one user holding every permission of the space but system administration, so authorization passes alike for
/// all of them and only the credential's kind differs; the policy itself is set with the internal user, outside any request.
/// </summary>
public class AgentRiskGateIntegrationTests : IntegrationTestBase<AgentRiskGateIntegrationTests>
{
    private const int SpaceId = 1;
    private const int OtherSpaceId = 2;
    private const int UserId = 4711;

    public AgentRiskGateIntegrationTests() : base("AgentRiskGate", "squid_it_agent_risk_gate", Register)
    {
    }

    private static void Register(ContainerBuilder builder)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = "squid-integration-agent-risk-gate-key" }).Build();

        builder.RegisterInstance(new JwtSymmetricKeySetting(configuration)).AsSelf();
    }


    public enum Caller
    {
        Internal,
        Session,
        UserKey,
        BootstrapKey,
        AiAgentKey,

        // An AI-agent key of a system administrator: every permission passes, so only the gate can refuse.
        AiAgentKeyOfAdministrator
    }

    // ── Policy ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task ASpaceThatSetsNothing_HasTheDefaults()
    {
        var policy = await GetPolicyAsync(Caller.Internal);

        policy.AgentAccess.ShouldBe(AgentAccess.Enabled);
        policy.MediumRiskMode.ShouldBe(MediumRiskMode.Plan);
        policy.IsDefault.ShouldBeTrue();
        policy.LastModifiedDate.ShouldBeNull();
    }

    [Fact]
    public async Task ThePolicy_IsStoredAndReadBack_AndEachChangeButNotARepeatIsRecordedOnce()
    {
        var set = await SetPolicyAsync(AgentAccess.ReadOnly, MediumRiskMode.Direct);
        await SetPolicyAsync(AgentAccess.ReadOnly, MediumRiskMode.Direct);
        await SetPolicyAsync(AgentAccess.Disabled, MediumRiskMode.Direct);

        var read = await GetPolicyAsync(Caller.AiAgentKey, policyAllowsReads: false);

        set.AgentAccess.ShouldBe(AgentAccess.ReadOnly);
        set.IsDefault.ShouldBeFalse();
        set.LastModifiedDate.ShouldNotBeNull();
        read.ShouldBeNull("a Disabled space refuses even the policy read to an AI agent");
        (await GetPolicyAsync(Caller.Session)).AgentAccess.ShouldBe(AgentAccess.Disabled);
        (await ScalarAsync<string>($"SELECT agent_access || ':' || medium_risk_mode FROM space_agent_policy WHERE space_id = {SpaceId}")).ShouldBe("3:2");

        var events = await Run<IRepository, List<Event>>(r => r.QueryNoTracking<Event>(e => e.Category == EventCategory.SpaceAgentPolicyChanged).OrderBy(e => e.Id).ToListAsync());

        events.Count.ShouldBe(2);
        events.ShouldAllBe(e => e.SpaceId == SpaceId);
        JsonSerializer.Deserialize<DocumentEventReferences>(events[0].ReferencesJson).Changes.Select(c => $"{c.Field}:{c.OldValue}>{c.NewValue}").ShouldBe(["AgentAccess:Enabled>ReadOnly", "MediumRiskMode:Plan>Direct"]);
    }

    // The first save of a space is an upsert, so two at once both land (the later wins) instead of one failing on the primary key.
    [Fact]
    public async Task TwoFirstSavesAtOnce_BothSucceed()
    {
        await Task.WhenAll(SetPolicyAsync(AgentAccess.ReadOnly, MediumRiskMode.Plan), SetPolicyAsync(AgentAccess.Disabled, MediumRiskMode.Direct), SetPolicyAsync(AgentAccess.ReadOnly, MediumRiskMode.Direct));

        (await ScalarAsync<long>($"SELECT count(*) FROM space_agent_policy WHERE space_id = {SpaceId}")).ShouldBe(1L);
    }

    [Fact]
    public async Task AnAiAgent_CannotChangeThePolicy()
    {
        await Should.ThrowAsync<HumanOnlyOperationException>(() => SendAsync<UpdateSpaceAgentPolicyCommand, UpdateSpaceAgentPolicyResponse>(Caller.AiAgentKeyOfAdministrator, "agent-policy", new UpdateSpaceAgentPolicyCommand { SpaceId = SpaceId, AgentAccess = AgentAccess.Enabled, MediumRiskMode = MediumRiskMode.Direct }));

        (await ScalarAsync<long>("SELECT count(*) FROM space_agent_policy")).ShouldBe(0L);
    }

    // ── Gate ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ByDefault_AnAiAgentsLowChange_RunsWithAKey_AndIsRefusedWithoutOne()
    {
        var refused = $"no-key-{Guid.NewGuid():N}";
        var created = $"with-key-{Guid.NewGuid():N}";

        await Should.ThrowAsync<IdempotencyKeyRequiredException>(() => CreateEnvironmentAsync(Caller.AiAgentKey, null, refused));
        await CreateEnvironmentAsync(Caller.AiAgentKey, "agent-create", created);

        (await EnvironmentsNamedAsync(refused)).ShouldBe(0L);
        (await EnvironmentsNamedAsync(created)).ShouldBe(1L);
        (await RecordsAsync()).ShouldBe(1L, "only the admitted call reserved its key");
    }

    [Fact]
    public async Task ByDefault_AnAiAgentsMediumChange_NeedsAPlan_AndWritesNothing()
    {
        var id = await CreateEnvironmentAsync(Caller.Internal, null, $"medium-{Guid.NewGuid():N}");

        await Should.ThrowAsync<PlanRequiredException>(() => RenameAsync(Caller.AiAgentKey, "agent-rename", id, "renamed"));

        (await NameOfAsync(id)).ShouldNotBe("renamed");
        (await RecordsAsync()).ShouldBe(0L);
    }

    [Fact]
    public async Task DirectMode_LetsAMediumChangeThrough_UnlessItTouchesAProtectedEnvironment()
    {
        await SetPolicyAsync(AgentAccess.Enabled, MediumRiskMode.Direct);
        var open = await CreateEnvironmentAsync(Caller.Internal, null, $"open-{Guid.NewGuid():N}");
        var guarded = await CreateEnvironmentAsync(Caller.Internal, null, $"guarded-{Guid.NewGuid():N}");
        await ProtectAsync(guarded);

        await RenameAsync(Caller.AiAgentKey, "agent-open", open, "renamed-open");
        var refused = await Should.ThrowAsync<PlanRequiredException>(() => RenameAsync(Caller.AiAgentKey, "agent-guarded", guarded, "renamed-guarded"));

        refused.Risk.ShouldBe(Squid.Message.Enums.ChangeRisk.High);
        (await NameOfAsync(open)).ShouldBe("renamed-open");
        (await NameOfAsync(guarded)).ShouldNotBe("renamed-guarded");
    }

    [Fact]
    public async Task AReadOnlySpace_RefusesAnAiAgentsChanges_ButNotItsReads()
    {
        var id = await CreateEnvironmentAsync(Caller.Internal, null, $"ro-{Guid.NewGuid():N}");
        await SetPolicyAsync(AgentAccess.ReadOnly, MediumRiskMode.Plan);
        var name = $"ro-create-{Guid.NewGuid():N}";

        await Should.ThrowAsync<AiAgentWritesDisabledException>(() => CreateEnvironmentAsync(Caller.AiAgentKey, "agent-ro", name));
        var read = await RequestAsync<GetEnvironmentRequest, GetEnvironmentResponse>(Caller.AiAgentKey, new GetEnvironmentRequest { Id = id, SpaceId = SpaceId });

        read.Data.Id.ShouldBe(id);
        (await EnvironmentsNamedAsync(name)).ShouldBe(0L);
        (await RecordsAsync()).ShouldBe(0L);
    }

    [Fact]
    public async Task ADisabledSpace_RefusesAnAiAgentEvenAReadOrAKeyedLowChange()
    {
        var id = await CreateEnvironmentAsync(Caller.Internal, null, $"off-{Guid.NewGuid():N}");
        await SetPolicyAsync(AgentAccess.Disabled, MediumRiskMode.Plan);

        await Should.ThrowAsync<AiAgentAccessDisabledException>(() => RequestAsync<GetEnvironmentRequest, GetEnvironmentResponse>(Caller.AiAgentKey, new GetEnvironmentRequest { Id = id, SpaceId = SpaceId }));
        await Should.ThrowAsync<AiAgentAccessDisabledException>(() => CreateEnvironmentAsync(Caller.AiAgentKey, "agent-off", $"off-create-{Guid.NewGuid():N}"));

        (await RecordsAsync()).ShouldBe(0L);
    }

    // ── Spaces ──────────────────────────────────────────────────────────────

    // The space a message names is the caller's to choose, the space its resources are in is not: an AI agent (here an administrator's, so
    // authorization lets every space through) cannot leave a Disabled space's policy behind by naming no space or another one.
    [Theory]
    [InlineData(0)]
    [InlineData(SpaceId)]
    public async Task NamingNoSpaceOrAnother_DoesNotEscapeThePolicyOfTheSpaceTheResourceIsIn(int named)
    {
        var inB = await CreateEnvironmentAsync(Caller.Internal, null, $"in-b-{Guid.NewGuid():N}", OtherSpaceId);
        await SetPolicyAsync(AgentAccess.Disabled, MediumRiskMode.Direct, OtherSpaceId);
        await SetPolicyAsync(AgentAccess.Enabled, MediumRiskMode.Direct);

        await Should.ThrowAsync<AiAgentAccessDisabledException>(() => SendAsync<UpdateEnvironmentCommand, UpdateEnvironmentResponse>(Caller.AiAgentKeyOfAdministrator, $"agent-b-{named}", new UpdateEnvironmentCommand { Id = inB, SpaceId = named, Name = "renamed", Slug = $"renamed-{Guid.NewGuid():N}" }));

        (await NameOfAsync(inB)).ShouldNotBe("renamed");
        (await RecordsAsync()).ShouldBe(0L);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(SpaceId)]
    public async Task AProtectedEnvironmentOfAnotherSpace_IsFound_WhateverSpaceIsNamed(int named)
    {
        var inB = await CreateEnvironmentAsync(Caller.Internal, null, $"prod-b-{Guid.NewGuid():N}", OtherSpaceId);
        await ProtectAsync(inB, OtherSpaceId);
        await SetPolicyAsync(AgentAccess.Enabled, MediumRiskMode.Direct, OtherSpaceId);
        await SetPolicyAsync(AgentAccess.Enabled, MediumRiskMode.Direct);

        var refused = await Should.ThrowAsync<PlanRequiredException>(() => SendAsync<UpdateEnvironmentCommand, UpdateEnvironmentResponse>(Caller.AiAgentKeyOfAdministrator, $"agent-prod-b-{named}", new UpdateEnvironmentCommand { Id = inB, SpaceId = named, Name = "renamed", Slug = $"renamed-{Guid.NewGuid():N}" }));

        refused.Risk.ShouldBe(Squid.Message.Enums.ChangeRisk.High);
        (await NameOfAsync(inB)).ShouldNotBe("renamed");
    }

    // The lookup itself never trusts the space it is given alone: the environment is found in the space it is in.
    [Fact]
    public async Task TheProtectionLookup_FindsAnEnvironmentOutsideTheSpaceItWasGiven()
    {
        var inB = await CreateEnvironmentAsync(Caller.Internal, null, $"lookup-b-{Guid.NewGuid():N}", OtherSpaceId);
        await ProtectAsync(inB, OtherSpaceId);

        var reasons = await Run<IProtectedEnvironmentReasons, List<Squid.Message.Models.Plans.PlanRiskReasonDto>>(lookup => lookup.OfMessageAsync([SpaceId], new UpdateEnvironmentCommand { Id = inB, SpaceId = SpaceId }, CancellationToken.None));

        reasons.Select(r => r.EnvironmentId).ShouldBe([inB]);
    }

    [Fact]
    public async Task NamingNoSpaceAndOnlyResourcesThatResolveToNone_IsRefused()
    {
        await Should.ThrowAsync<AiAgentSpaceUnresolvedException>(() => SendAsync<UpdateEnvironmentCommand, UpdateEnvironmentResponse>(Caller.AiAgentKeyOfAdministrator, "agent-nowhere", new UpdateEnvironmentCommand { Id = int.MaxValue, SpaceId = 0, Name = "x", Slug = "x" }));

        (await RecordsAsync()).ShouldBe(0L);
    }

    // A task names no space of its own message: its space is where the task is.
    [Fact]
    public async Task ATaskOfADisabledSpace_IsRefusedToAnAiAgent_ThoughItsMessagesNameNoSpace()
    {
        var task = await InsertTaskAsync(OtherSpaceId);
        await SetPolicyAsync(AgentAccess.Disabled, MediumRiskMode.Plan, OtherSpaceId);

        await Should.ThrowAsync<AiAgentAccessDisabledException>(() => SendAsync<CancelServerTaskCommand, CancelServerTaskResponse>(Caller.AiAgentKeyOfAdministrator, "agent-cancel", new CancelServerTaskCommand { TaskId = task }));
        await Should.ThrowAsync<AiAgentAccessDisabledException>(() => RequestAsync<GetServerTaskRequest, GetServerTaskResponse>(Caller.AiAgentKeyOfAdministrator, new GetServerTaskRequest { TaskId = task }));

        (await ScalarAsync<string>($"SELECT state FROM server_task WHERE id = {task}")).ShouldBe("Executing");
    }

    // ── Space-resolution rule ───────────────────────────────────────────────

    // A space of 0 is never the default space for an agent: a machine policy created with it would land in the default space whatever that
    // space's policy says, so it is refused and nothing is written.
    [Fact]
    public async Task AMachinePolicyCreatedInSpaceZero_IsRefused_AndNothingIsWritten()
    {
        var before = await ScalarAsync<long>("SELECT count(*) FROM machine_policy");

        await Should.ThrowAsync<AiAgentSpaceUnresolvedException>(() => SendAsync<CreateMachinePolicyCommand, CreateMachinePolicyResponse>(Caller.AiAgentKeyOfAdministrator, "agent-policy-0", new CreateMachinePolicyCommand { MachinePolicy = new MachinePolicyDto { SpaceId = 0, Name = $"zero-{Guid.NewGuid():N}" } }));

        (await ScalarAsync<long>("SELECT count(*) FROM machine_policy")).ShouldBe(before);
        (await RecordsAsync()).ShouldBe(0L);
    }

    // No space is never every space: a list that would answer every space's rows is refused to an agent.
    [Fact]
    public async Task AListNamingNoSpace_IsRefused_InsteadOfListingEverySpace()
    {
        await Should.ThrowAsync<AiAgentSpaceUnresolvedException>(() => RequestAsync<GetEnvironmentsRequest, GetEnvironmentsResponse>(Caller.AiAgentKeyOfAdministrator, new GetEnvironmentsRequest { SpaceId = null }));
        await Should.ThrowAsync<AiAgentSpaceUnresolvedException>(() => RequestAsync<GetMachinePoliciesRequest, GetMachinePoliciesResponse>(Caller.AiAgentKeyOfAdministrator, new GetMachinePoliciesRequest { SpaceId = null }));

        (await RequestAsync<GetEnvironmentsRequest, GetEnvironmentsResponse>(Caller.Internal, new GetEnvironmentsRequest { SpaceId = null })).ShouldNotBeNull("anyone but an agent lists as before");
    }

    // A space named by another property than ISpaceScoped ([LocatesSpace]) is the space whose policy applies.
    [Fact]
    public async Task ASpaceNamedByItsOwnId_OrATeamsSpace_IsHeldToThatSpacesPolicy()
    {
        await SetPolicyAsync(AgentAccess.Disabled, MediumRiskMode.Plan, OtherSpaceId);
        var team = $"team-{Guid.NewGuid():N}";

        await Should.ThrowAsync<AiAgentAccessDisabledException>(() => SendAsync<UpdateSpaceCommand, UpdateSpaceResponse>(Caller.AiAgentKeyOfAdministrator, "agent-space", new UpdateSpaceCommand { Id = OtherSpaceId, Name = "renamed" }));
        await Should.ThrowAsync<AiAgentAccessDisabledException>(() => SendAsync<CreateTeamCommand, CreateTeamResponse>(Caller.AiAgentKeyOfAdministrator, "agent-team", new CreateTeamCommand { SpaceId = OtherSpaceId, Name = team }));

        (await ScalarAsync<long>($"SELECT count(*) FROM team WHERE name = '{team}'")).ShouldBe(0L);
    }

    // ── What a change reaches ───────────────────────────────────────────────

    // A machine policy's health-check script runs on every machine using it: changing it touches their environments.
    [Fact]
    public async Task AMachinePolicyUsedByAMachineOfAProtectedEnvironment_RaisesItsChangeToHigh()
    {
        await SetPolicyAsync(AgentAccess.Enabled, MediumRiskMode.Direct);
        var prod = await CreateEnvironmentAsync(Caller.Internal, null, $"prod-{Guid.NewGuid():N}");
        await ProtectAsync(prod);
        var policy = (await SendAsync<CreateMachinePolicyCommand, CreateMachinePolicyResponse>(Caller.Internal, null, new CreateMachinePolicyCommand { MachinePolicy = new MachinePolicyDto { SpaceId = SpaceId, Name = $"policy-{Guid.NewGuid():N}" } })).Data;
        await InsertMachineAsync(prod, policy.Id);

        var refused = await Should.ThrowAsync<PlanRequiredException>(() => SendAsync<UpdateMachinePolicyCommand, UpdateMachinePolicyResponse>(Caller.AiAgentKeyOfAdministrator, "agent-policy-edit", new UpdateMachinePolicyCommand { Id = policy.Id, MachinePolicy = new MachinePolicyDto { SpaceId = SpaceId, Name = "renamed" } }));

        refused.Risk.ShouldBe(Squid.Message.Enums.ChangeRisk.High);
        (await ScalarAsync<string>($"SELECT name FROM machine_policy WHERE id = {policy.Id}")).ShouldBe(policy.Name);
    }

    [Fact]
    public async Task AVariableScopedToAMachineOfAProtectedEnvironment_TouchesIt()
    {
        var prod = await CreateEnvironmentAsync(Caller.Internal, null, $"prod-var-{Guid.NewGuid():N}");
        await ProtectAsync(prod);
        var machine = await InsertMachineAsync(prod, null);
        var command = new CreateVariableSetCommand { SpaceId = SpaceId, Name = "vars", Variables = [new VariableModel { Name = "a", Value = "b", Scopes = [new VariableScopeModel { ScopeType = VariableScopeType.Machine, ScopeValue = machine.ToString() }] }] };

        var reasons = await Run<IProtectedEnvironmentReasons, List<Squid.Message.Models.Plans.PlanRiskReasonDto>>(lookup => lookup.OfMessageAsync([SpaceId], command, CancellationToken.None));

        reasons.Select(r => r.EnvironmentId).ShouldBe([prod]);
    }

    // A scope matches as a deployment matches it: by id, or by name in any case; a machine's environments; a target tag's machines' environments.
    [Theory]
    [InlineData(VariableScopeType.Environment, "id", true)]
    [InlineData(VariableScopeType.Environment, "name", true)]
    [InlineData(VariableScopeType.Environment, "NAME", true)]
    [InlineData(VariableScopeType.Environment, "unknown", false)]
    [InlineData(VariableScopeType.Machine, "name", true)]
    [InlineData(VariableScopeType.Machine, "id", true)]
    [InlineData(VariableScopeType.Role, "tag", true)]
    [InlineData(VariableScopeType.Role, "TAG", true)]
    public async Task AVariableScopedAnyWayADeploymentMatches_ReachesTheProtectedEnvironment(VariableScopeType type, string form, bool reached)
    {
        var world = await ProtectedWorldAsync();
        var command = new CreateVariableSetCommand { SpaceId = SpaceId, Name = "vars", Variables = [new VariableModel { Name = "DbPassword", Value = "x", Scopes = [new VariableScopeModel { ScopeType = type, ScopeValue = world.ScopeValue(type, form) }] }] };

        var reasons = await ReasonsAsync(command);

        (reasons.Count > 0).ShouldBe(reached);
        if (reached) reasons.Select(r => r.EnvironmentId).ShouldBe([world.Environment]);
    }

    // What a set already holds counts too: a write that removes a Production-scoped variable (stored by name) touches Production.
    [Fact]
    public async Task AVariableStoredScopedByName_IsReached_WhenItsSetIsRewritten()
    {
        var world = await ProtectedWorldAsync();
        var set = await InsertVariableSetAsync(VariableScopeType.Environment, world.EnvironmentName.ToLowerInvariant());

        var reasons = await ReasonsAsync(new UpdateVariableSetCommand { Id = set, SpaceId = SpaceId, Name = "vars", Variables = [] });

        reasons.Select(r => r.EnvironmentId).ShouldBe([world.Environment]);
    }

    // Sent directly where Medium changes may go without a plan, a variable scoped to Production by name is still High: refused, nothing written.
    [Fact]
    public async Task AnAgentsDirectWriteScopingAVariableToAProtectedEnvironmentByName_NeedsAPlan()
    {
        await SetPolicyAsync(AgentAccess.Enabled, MediumRiskMode.Direct);
        var world = await ProtectedWorldAsync();
        var set = await InsertVariableSetAsync(VariableScopeType.Channel, "1");
        var command = new UpdateVariableSetCommand { Id = set, SpaceId = SpaceId, Name = "vars", OwnerType = Squid.Message.Enums.VariableSetOwnerType.LibraryVariableSet, Variables = [new VariableModel { Name = "DbPassword", Value = "secret", Scopes = [new VariableScopeModel { ScopeType = VariableScopeType.Environment, ScopeValue = world.EnvironmentName.ToLowerInvariant() }] }] };

        var refused = await Should.ThrowAsync<PlanRequiredException>(() => SendAsync<UpdateVariableSetCommand, UpdateVariableSetResponse>(Caller.AiAgentKeyOfAdministrator, "agent-vars", command));

        refused.Risk.ShouldBe(Squid.Message.Enums.ChangeRisk.High);
        (await ScalarAsync<long>($"SELECT count(*) FROM variable WHERE variable_set_id = {set} AND value = 'secret'")).ShouldBe(0L);
        (await RecordsAsync()).ShouldBe(0L);
    }

    // A lifecycle reaches the environments its stored phases deploy to: moving a channel onto it, or rewriting it without that phase, touches them.
    [Fact]
    public async Task ALifecycleReachingAProtectedEnvironment_IsReached_ThroughAnyMessageNamingIt()
    {
        var world = await ProtectedWorldAsync();
        var lifecycle = await InsertLifecycleAsync(world.Environment);

        var channel = await ReasonsAsync(new CreateChannelCommand { Channel = new Squid.Message.Models.Deployments.Channel.CreateOrUpdateChannelModel { Name = "c", ProjectId = int.MaxValue, LifecycleId = lifecycle, SpaceId = SpaceId } });
        var rewritten = await ReasonsAsync(new UpdateLifeCycleCommand { Id = lifecycle, LifecyclePhase = new CreateOrUpdateLifeCycleModel { Phases = [] } });

        channel.Select(r => r.EnvironmentId).ShouldBe([world.Environment]);
        rewritten.Select(r => r.EnvironmentId).ShouldBe([world.Environment]);
    }

    // A library variable set reaches what its variables are scoped to (here a target tag by name): a project including it touches those environments.
    [Fact]
    public async Task ALibraryVariableSetScopedToAProtectedEnvironmentsMachines_IsReached_ByAProjectIncludingIt()
    {
        var world = await ProtectedWorldAsync();
        var set = await InsertVariableSetAsync(VariableScopeType.Role, world.Tag.ToUpperInvariant());
        var library = await InsertLibraryVariableSetAsync(set);

        var reasons = await ReasonsAsync(new CreateProjectCommand { Project = new Squid.Message.Models.Deployments.Project.CreateOrUpdateProjectModel { Name = "p", Slug = "p", SpaceId = SpaceId, IncludedLibraryVariableSetIds = [library] } });

        reasons.Select(r => r.EnvironmentId).ShouldBe([world.Environment]);
    }

    [Fact]
    public async Task ALifecyclePhaseTargetingAProtectedEnvironment_TouchesIt()
    {
        var prod = await CreateEnvironmentAsync(Caller.Internal, null, $"prod-life-{Guid.NewGuid():N}");
        await ProtectAsync(prod);
        var command = new UpdateLifeCycleCommand { Id = int.MaxValue, LifecyclePhase = new CreateOrUpdateLifeCycleModel { Phases = [new LifecyclePhaseModel { Name = "p", OptionalDeploymentTargetIds = [prod] }] } };

        var reasons = await Run<IProtectedEnvironmentReasons, List<Squid.Message.Models.Plans.PlanRiskReasonDto>>(lookup => lookup.OfMessageAsync([SpaceId], command, CancellationToken.None));

        reasons.Select(r => r.EnvironmentId).ShouldBe([prod]);
    }

    // Whatever the policy and protection, a person, CI or an install key sends what it sent before: Medium without a plan, Low without a key.
    [Theory]
    [InlineData(Caller.Session)]
    [InlineData(Caller.UserKey)]
    [InlineData(Caller.BootstrapKey)]
    public async Task AnyOtherCaller_IsUnaffected_ByThePolicyOrProtection(Caller caller)
    {
        var id = await CreateEnvironmentAsync(Caller.Internal, null, $"other-{Guid.NewGuid():N}");
        await ProtectAsync(id);
        await SetPolicyAsync(AgentAccess.Disabled, MediumRiskMode.Plan);
        var name = $"other-create-{Guid.NewGuid():N}";

        await RenameAsync(caller, null, id, $"renamed-{caller}");
        await CreateEnvironmentAsync(caller, null, name);

        (await NameOfAsync(id)).ShouldBe($"renamed-{caller}");
        (await EnvironmentsNamedAsync(name)).ShouldBe(1L);
        (await RecordsAsync()).ShouldBe(0L, "no key was sent, so none was reserved");
    }

    // ── Calls ───────────────────────────────────────────────────────────────

    private async Task<int> CreateEnvironmentAsync(Caller caller, string key, string name, int spaceId = SpaceId)
    {
        var created = await SendAsync<CreateEnvironmentCommand, CreateEnvironmentResponse>(caller, key, new CreateEnvironmentCommand { SpaceId = spaceId, Name = name, Slug = name });

        return created.Data.Environment.Id;
    }

    private Task<UpdateEnvironmentResponse> RenameAsync(Caller caller, string key, int id, string name) => SendAsync<UpdateEnvironmentCommand, UpdateEnvironmentResponse>(caller, key, new UpdateEnvironmentCommand { Id = id, SpaceId = SpaceId, Name = name, Slug = $"{name}-{Guid.NewGuid():N}" });

    private Task ProtectAsync(int id, int spaceId = SpaceId) => SendAsync<UpdateEnvironmentProtectionCommand, UpdateEnvironmentProtectionResponse>(Caller.Internal, null, new UpdateEnvironmentProtectionCommand { Id = id, SpaceId = spaceId, IsProtected = true });

    /// <summary>A protected environment, and a machine in it carrying a target tag: what scopes can name, by id or by name.</summary>
    private sealed record ProtectedWorld(int Environment, string EnvironmentName, int Machine, string MachineName, string Tag)
    {
        public string ScopeValue(VariableScopeType type, string form) => (type, form) switch
        {
            (_, "unknown") => "no-such-thing",
            (VariableScopeType.Environment, "id") => Environment.ToString(),
            (VariableScopeType.Environment, "name") => EnvironmentName,
            (VariableScopeType.Environment, "NAME") => EnvironmentName.ToUpperInvariant(),
            (VariableScopeType.Machine, "id") => Machine.ToString(),
            (VariableScopeType.Machine, "name") => MachineName.ToUpperInvariant(),
            (VariableScopeType.Role, "tag") => Tag,
            (VariableScopeType.Role, "TAG") => Tag.ToUpperInvariant(),
            _ => throw new ArgumentOutOfRangeException(nameof(form))
        };
    }

    private async Task<ProtectedWorld> ProtectedWorldAsync()
    {
        var name = $"Prod-{Guid.NewGuid():N}";
        var environment = await CreateEnvironmentAsync(Caller.Internal, null, name);
        await ProtectAsync(environment);
        var tag = $"Tag-{Guid.NewGuid():N}";
        var machine = await InsertMachineAsync(environment, null, tag);
        var machineName = await ScalarAsync<string>($"SELECT name FROM machine WHERE id = {machine}");

        return new ProtectedWorld(environment, name, machine, machineName, tag);
    }

    private Task<List<Squid.Message.Models.Plans.PlanRiskReasonDto>> ReasonsAsync(object message) => Run<IProtectedEnvironmentReasons, List<Squid.Message.Models.Plans.PlanRiskReasonDto>>(lookup => lookup.OfMessageAsync([SpaceId], message, CancellationToken.None));

    private async Task<int> InsertVariableSetAsync(VariableScopeType type, string value)
    {
        var set = new VariableSet { SpaceId = SpaceId, Name = "stored", OwnerType = Squid.Message.Enums.VariableSetOwnerType.LibraryVariableSet, OwnerId = 0 };

        await SaveAsync(set);

        var variable = new Variable { VariableSetId = set.Id, Name = "DbPassword", Value = "x" };

        await SaveAsync(variable);
        await SaveAsync(new VariableScope { VariableId = variable.Id, ScopeType = type, ScopeValue = value });

        return set.Id;
    }

    private async Task<int> InsertLibraryVariableSetAsync(int variableSetId)
    {
        var library = new LibraryVariableSet { Name = $"library-{Guid.NewGuid():N}", VariableSetId = variableSetId, SpaceId = SpaceId, ContentType = "Variables", Json = "{}" };

        await SaveAsync(library);

        return library.Id;
    }

    private async Task<int> InsertLifecycleAsync(int environmentId)
    {
        var lifecycle = new Lifecycle { Name = $"life-{Guid.NewGuid():N}", Slug = $"life-{Guid.NewGuid():N}", SpaceId = SpaceId };

        await SaveAsync(lifecycle);

        var phase = new LifecyclePhase { LifecycleId = lifecycle.Id, Name = "prod", SortOrder = 1 };

        await SaveAsync(phase);
        await SaveAsync(new LifecyclePhaseEnvironment { PhaseId = phase.Id, EnvironmentId = environmentId, TargetType = Squid.Message.Enums.Deployments.LifecyclePhaseEnvironmentTargetType.Optional });

        return lifecycle.Id;
    }

    private Task SaveAsync<T>(T entity) where T : class, Squid.Core.Persistence.Entities.IEntity => Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        await repository.InsertAsync(entity);
        await unitOfWork.SaveChangesAsync();
    });

    private async Task<int> InsertMachineAsync(int environmentId, int? machinePolicyId, string tag = "web")
    {
        var name = $"risk-gate-machine-{Guid.NewGuid():N}";
        var machine = new Machine { Name = name, Roles = $"[\"{tag}\"]", EnvironmentIds = $"[{environmentId}]", SpaceId = SpaceId, Endpoint = "{}", Slug = name, MachinePolicyId = machinePolicyId };

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(machine);
            await unitOfWork.SaveChangesAsync();
        });

        return machine.Id;
    }

    private async Task<int> InsertTaskAsync(int spaceId)
    {
        var task = new ServerTask { Name = "risk-gate-task", Description = "", ErrorMessage = "", ConcurrencyTag = "", State = "Executing", JSON = "{}", BusinessProcessState = "", ServerTaskType = "Deploy", JobId = "", DataVersion = Array.Empty<byte>(), SpaceId = spaceId };

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(task);
            await unitOfWork.SaveChangesAsync();
        });

        return task.Id;
    }

    private async Task<Squid.Message.Models.AiAgents.SpaceAgentPolicyDto> SetPolicyAsync(AgentAccess access, MediumRiskMode mode, int spaceId = SpaceId)
    {
        var response = await SendAsync<UpdateSpaceAgentPolicyCommand, UpdateSpaceAgentPolicyResponse>(Caller.Internal, null, new UpdateSpaceAgentPolicyCommand { SpaceId = spaceId, AgentAccess = access, MediumRiskMode = mode });

        return response.Data;
    }

    private async Task<Squid.Message.Models.AiAgents.SpaceAgentPolicyDto> GetPolicyAsync(Caller caller, bool policyAllowsReads = true)
    {
        try
        {
            return (await RequestAsync<GetSpaceAgentPolicyRequest, GetSpaceAgentPolicyResponse>(caller, new GetSpaceAgentPolicyRequest { SpaceId = SpaceId })).Data;
        }
        catch (AiAgentAccessDisabledException) when (!policyAllowsReads)
        {
            return null;
        }
    }

    private Task<TResponse> SendAsync<TMessage, TResponse>(Caller caller, string key, TMessage message) where TMessage : class, ICommand where TResponse : class, IResponse => InRequestAsync(caller, key, mediator => mediator.SendAsync<TMessage, TResponse>(message));

    private Task<TResponse> RequestAsync<TMessage, TResponse>(Caller caller, TMessage message) where TMessage : class, IRequest where TResponse : class, IResponse => InRequestAsync(caller, null, mediator => mediator.RequestAsync<TMessage, TResponse>(message));

    /// <summary>Runs <paramref name="send"/> in a scope of its own, inside an HTTP request of <paramref name="caller"/> carrying <paramref name="key"/> (none when null).</summary>
    private async Task<TResponse> InRequestAsync<TResponse>(Caller caller, string key, Func<IMediator, Task<TResponse>> send)
    {
        if (caller != Caller.Internal) await GrantAsync();

        var accessor = CurrentScope.Resolve<IHttpContextAccessor>();
        ICurrentUser user = caller is Caller.Internal or Caller.AiAgentKeyOfAdministrator ? new InternalUser() : new Member(UserId);

        accessor.HttpContext = Request(caller, key);

        try
        {
            return await Run(send, b => b.RegisterInstance(user).As<ICurrentUser>());
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    private static DefaultHttpContext Request(Caller caller, string key)
    {
        if (caller == Caller.Internal) return null;

        var http = new DefaultHttpContext { User = new ClaimsPrincipal(Identity(caller)) };

        if (key != null) http.Request.Headers["Idempotency-Key"] = key;

        return http;
    }

    private static ClaimsIdentity Identity(Caller caller) => caller switch
    {
        Caller.Session => new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, UserId.ToString())], AuthenticationSchemeConstants.JwtSessionAuthenticationType),
        Caller.UserKey => KeyIdentity(ApiKeyKind.User),
        Caller.BootstrapKey => KeyIdentity(ApiKeyKind.Bootstrap),
        Caller.AiAgentKey or Caller.AiAgentKeyOfAdministrator => KeyIdentity(ApiKeyKind.AiAgent),
        _ => throw new ArgumentOutOfRangeException(nameof(caller))
    };

    private static ClaimsIdentity KeyIdentity(ApiKeyKind kind) => new([new Claim(ClaimTypes.NameIdentifier, UserId.ToString()), new Claim(SquidClaimTypes.ApiKeyId, "901"), new Claim(SquidClaimTypes.ApiKeyKind, kind.ToString())], AuthenticationSchemeConstants.ApiKeyAuthenticationScheme);

    private sealed class Member(int id) : ICurrentUser
    {
        public int? Id => id;
        public string Name => $"risk-gate-member-{id}";
        public bool IsInternal => false;
    }

    private async Task GrantAsync()
    {
        if (await ScalarAsync<long>($"SELECT count(*) FROM team_member WHERE user_id = {UserId}") > 0) return;

        await Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>(async (teams, roles, scopedRoles) =>
        {
            var role = new UserRole { Name = "risk-gate-everything-but-administration", IsBuiltIn = false };
            await roles.AddAsync(role);
            await roles.SetPermissionsAsync(role.Id, Enum.GetValues<Permission>().Where(p => p != Permission.AdministerSystem).Select(p => p.ToString()).ToList());

            var team = new Team { Name = "risk-gate-team", SpaceId = SpaceId };
            await teams.AddAsync(team);
            await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = UserId });
            await scopedRoles.AddAsync(new ScopedUserRole { TeamId = team.Id, UserRoleId = role.Id, SpaceId = SpaceId });
        });
    }

    // ── Database ────────────────────────────────────────────────────────────

    private Task<long> RecordsAsync() => ScalarAsync<long>("SELECT count(*) FROM idempotency_record");

    private Task<long> EnvironmentsNamedAsync(string name) => ScalarAsync<long>($"SELECT count(*) FROM environment WHERE name = '{name}'");

    private Task<string> NameOfAsync(int id) => ScalarAsync<string>($"SELECT name FROM environment WHERE id = {id}");

    private Task<T> ScalarAsync<T>(string sql) => Run<SquidDbContext, T>(async context =>
    {
        await using var connection = new NpgsqlConnection(context.Database.GetConnectionString());
        await connection.OpenAsync();

        await using var command = new NpgsqlCommand(sql, connection);

        return (T)Convert.ChangeType(await command.ExecuteScalarAsync(), typeof(T));
    });
}
