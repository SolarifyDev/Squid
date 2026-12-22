using System.Data.Common;
using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Messaging;
using Squid.Core.Services.Plans;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Models.AiAgents;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.AiAgents;

/// <summary>
/// Decides, by risk and by the agent policy of the spaces it touches, whether an AI agent may send the message it submitted
/// (<see cref="AgentRiskPolicy"/>). Any other caller passes untouched: nothing is built, looked up or thrown, so people, CI and install keys
/// behave exactly as before.
/// </summary>
public interface IAgentRiskGate : IScopedDependency
{
    /// <summary>Throws the refusal of a submitted message an AI agent may not send; returns for everything else.</summary>
    Task EnsureAllowedAsync(object message, CancellationToken ct);

    /// <summary>The access the strictest policy among the spaces <paramref name="message"/> touches gives AI agents (the spaces and policy the gate itself decides by); throws <see cref="AiAgentSpaceUnresolvedException"/> when it lands in none.</summary>
    Task<AgentAccess> AccessOfAsync(object message, CancellationToken ct);
}

/// <summary>
/// The spaces of a message are the one it names and every space its resources are really in (as authorization resolves them): the caller
/// controls the first, never the others. The strictest policy among them applies, and protection is looked up in each of them. A message that
/// names resources none of which resolves to a space (and names no space itself) is refused: no space means no policy to apply. The heavy
/// dependencies are lazy, so a call that is not an AI agent's builds none of them.
/// </summary>
public sealed class AgentRiskGate(ICallerOriginAccessor origin, IAgentCallContext callContext, IDryRunScope dryRun, AgentRiskGateServices services) : IAgentRiskGate
{
    public async Task EnsureAllowedAsync(object message, CancellationToken ct)
    {
        if (!origin.IsAiAgent) return;

        var spaces = await SpacesOfAsync(message, ct).ConfigureAwait(false);
        var facts = await GatherFactsAsync(message, spaces, ct).ConfigureAwait(false);

        Enforce(AgentRiskPolicy.Decide(facts), message.GetType().Name, spaces, facts.Risk);
    }

    public async Task<AgentAccess> AccessOfAsync(object message, CancellationToken ct)
    {
        var spaces = await SpacesOfAsync(message, ct).ConfigureAwait(false);
        var policy = await services.Policies.Value.GetStrictestAsync(spaces, ct).ConfigureAwait(false);

        return policy.AgentAccess;
    }

    // The space-resolution rule (AgentSpaceRule): a message that acts in a space must land in at least one concrete space, from the space it
    // names, the spaces its resources are in, or the space a property locates; a space of 0 or none never means the default space or all of them.
    private async Task<IReadOnlyCollection<int>> SpacesOfAsync(object message, CancellationToken ct)
    {
        var named = (message as ISpaceScoped)?.SpaceId ?? 0;
        var resources = await services.Targets.Value.ResolveSpacesAsync(message, ct).ConfigureAwait(false);
        var located = await LocatedSpacesAsync(message, ct).ConfigureAwait(false);
        var spaces = resources.SpaceIds.Concat(located.SpaceIds).Append(named).Where(id => id > 0).Distinct().ToList();

        if (spaces.Count == 0 && !resources.IncludesSystem && !located.IncludesSystem && AgentSpaceRule.IsSpaceLevel(message.GetType()))
            throw new AiAgentSpaceUnresolvedException(message.GetType().Name);

        return spaces;
    }

    // [LocatesSpace]: a space id as it is, or a resource's space as its resolver locates it (a resource of no space being a system one when its kind says so).
    private async Task<ResourceSpaces> LocatedSpacesAsync(object message, CancellationToken ct)
    {
        var spaces = new HashSet<int>();
        var includesSystem = false;

        foreach (var (property, kind) in AgentSpaceRule.LocatorsOf(message.GetType()))
        {
            var ids = AgentSpaceRule.ReadIds(property, message).ToList();

            if (kind is not { } resourceKind)
            {
                spaces.UnionWith(ids);
                continue;
            }

            if (ids.Count == 0) continue;

            var resolver = services.Resolvers.Value.Get(resourceKind);
            var located = await resolver.LocateAsync(ids, ct).ConfigureAwait(false);

            spaces.UnionWith(located.Select(l => l.SpaceId).OfType<int>());
            includesSystem |= resolver.IsSystemWhenSpaceless && located.Any(l => l.SpaceId == null);
        }

        return new ResourceSpaces(spaces, includesSystem);
    }

    private async Task<AgentCallFacts> GatherFactsAsync(object message, IReadOnlyCollection<int> spaces, CancellationToken ct)
    {
        var policy = await services.Policies.Value.GetStrictestAsync(spaces, ct).ConfigureAwait(false);
        var credentials = callContext.CredentialsFor(message);
        var declared = AgentRiskPolicy.EffectiveRisk(MessageMetadata.RiskOf(message.GetType()), touchesProtectedEnvironment: false);
        var facts = new AgentCallFacts(KindOf(message, credentials), policy.AgentAccess, policy.MediumRiskMode, declared, IsPlannable(message), !string.IsNullOrWhiteSpace(credentials?.IdempotencyKey));

        if (!AgentRiskPolicy.DependsOnProtection(facts)) return facts;

        return await TouchesProtectedEnvironmentAsync(message, spaces, ct).ConfigureAwait(false) ? facts with { Risk = ChangeRisk.High } : facts;
    }

    // Only a direct change ever depends on it, so the catalog of what a plan can hold is not read for anything else.
    private bool IsPlannable(object message) => services.Plannable.Value.WhyNotPlannable(message.GetType()) == null;

    // The plan driver marks an operation it runs with the plan's id (never anything a client sends); a dry run is marked by whoever sends it.
    private AgentCallKind KindOf(object message, AgentCallCredentials credentials)
    {
        var sent = AgentRiskPolicy.KindWhenSent(message.GetType());

        if (sent != AgentCallKind.Direct) return sent;

        if (dryRun.IsMarked(message)) return AgentCallKind.Previewed;

        return credentials?.AppliedPlanId != null ? AgentCallKind.PlanOperation : AgentCallKind.Direct;
    }

    // Unknown must not mean unprotected: a lookup the database failed counts as touching one, so the change goes through a plan, whose preview
    // reports the failure. Anything else (a resource that does not exist, an invalid request) reaches the caller as it is.
    private async Task<bool> TouchesProtectedEnvironmentAsync(object message, IReadOnlyCollection<int> spaces, CancellationToken ct)
    {
        try
        {
            var reasons = await services.ProtectedEnvironments.Value.OfMessageAsync(spaces, message, ct).ConfigureAwait(false);

            return reasons.Count > 0;
        }
        catch (Exception ex) when (IsInfrastructureFailure(ex))
        {
            Log.Warning(ex, "Could not tell whether {Message} touches a protected environment; it is treated as if it does", message.GetType().Name);

            return true;
        }
    }

    public static bool IsInfrastructureFailure(Exception ex) => ex is DbException or TimeoutException || ex.InnerException is DbException or TimeoutException;

    private static void Enforce(AgentGateVerdict verdict, string messageType, IReadOnlyCollection<int> spaces, ChangeRisk risk)
    {
        switch (verdict)
        {
            case AgentGateVerdict.AccessDisabled: throw new AiAgentAccessDisabledException(spaces.FirstOrDefault());
            case AgentGateVerdict.WritesDisabled: throw new AiAgentWritesDisabledException(spaces.FirstOrDefault(), messageType);
            case AgentGateVerdict.PlanRequired: throw new PlanRequiredException(messageType, risk);
            case AgentGateVerdict.NotAvailable: throw new NotAvailableToAiAgentsException(messageType);
            case AgentGateVerdict.IdempotencyKeyRequired: throw new IdempotencyKeyRequiredException(messageType);
        }
    }
}

/// <summary>What the gate reads only for an AI agent's call, each built on first use: the policies, where a message's resources are, the resolvers that locate a space, what a plan can hold, and protected environments.</summary>
public sealed class AgentRiskGateServices(Lazy<ISpaceAgentPolicyService> policies, Lazy<IMessageScopeTargetResolver> targets, Lazy<IResourceScopeResolverRegistry> resolvers, Lazy<IPlannableOperations> plannable, Lazy<IProtectedEnvironmentReasons> protectedEnvironments) : IScopedDependency
{
    public Lazy<ISpaceAgentPolicyService> Policies { get; } = policies;

    public Lazy<IMessageScopeTargetResolver> Targets { get; } = targets;

    public Lazy<IResourceScopeResolverRegistry> Resolvers { get; } = resolvers;

    public Lazy<IPlannableOperations> Plannable { get; } = plannable;

    public Lazy<IProtectedEnvironmentReasons> ProtectedEnvironments { get; } = protectedEnvironments;
}
