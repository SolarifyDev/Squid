using Squid.Api.Assistant.Runs.Exceptions;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Assistant.Identity;
using Squid.Core.Services.Assistant.Identity.Exceptions;
using Squid.Core.Services.Assistant.Runners;
using Squid.Core.Services.Assistant.Runs;
using Squid.Core.Services.Assistant.Settings;
using Squid.Core.Services.Identity;

namespace Squid.Api.Assistant.Runs;

/// <summary>
/// Whether a run may still call the model. A run has no time limit, so what let it start is asked again before every model call: the assistant is still switched on, its owner is still an active person
/// and still a member of the space, and the space still allows AI agents. Settings are read through <see cref="IAssistantModelStatusReader"/> (the key is never decrypted: that costs 600,000 PBKDF2 rounds).
/// </summary>
public interface IAssistantRunGate
{
    /// <summary>The current limits, or throws <see cref="AssistantRunUnavailableException"/> saying what no longer holds.</summary>
    Task<AssistantRunLimits> EnsureAllowedAsync(RunOwner owner, CancellationToken ct);

    /// <summary>
    /// The same questions for a run of a person's own computer, which needs the built-in assistant to be neither configured nor on: "My computer" is still allowed, the person is still active and a member, the space still allows AI agents and the
    /// computer was not removed. Throws <see cref="AssistantRunUnavailableException"/>, or <see cref="AssistantRunRunnerRevokedException"/> for a removed computer.
    /// </summary>
    Task EnsureLocalAllowedAsync(RunOwner owner, CancellationToken ct);
}

public sealed class AssistantRunGate(IAssistantModelStatusReader status, IAssistantPrincipalFactory principals, ISpaceMembershipResolver membership, ISpaceAgentPolicyService policies, IAssistantRunnerStore runners) : IAssistantRunGate
{
    public async Task<AssistantRunLimits> EnsureAllowedAsync(RunOwner owner, CancellationToken ct)
    {
        var current = await status.GetAsync(ct).ConfigureAwait(false);

        if (!current.Enabled)
            throw new AssistantRunUnavailableException("it is switched off");

        await EnsureOwnerIsActiveAsync(owner, ct).ConfigureAwait(false);
        await EnsureOwnerIsMemberAsync(owner, ct).ConfigureAwait(false);
        await EnsureSpaceAllowsAgentsAsync(owner, ct).ConfigureAwait(false);

        return current.Limits;
    }

    public async Task EnsureLocalAllowedAsync(RunOwner owner, CancellationToken ct)
    {
        var current = await status.GetAsync(ct).ConfigureAwait(false);

        if (!current.Limits.AllowLocalEngines)
            throw new AssistantRunUnavailableException("running the assistant on a person's own computer is switched off");

        await EnsureRunnerIsNotRevokedAsync(owner, ct).ConfigureAwait(false);
        await EnsureOwnerIsActiveAsync(owner, ct).ConfigureAwait(false);
        await EnsureOwnerIsMemberAsync(owner, ct).ConfigureAwait(false);
        await EnsureSpaceAllowsAgentsAsync(owner, ct).ConfigureAwait(false);
    }

    private async Task EnsureRunnerIsNotRevokedAsync(RunOwner owner, CancellationToken ct)
    {
        var runner = owner.RunnerId == null ? null : await runners.FindAsync(owner.RunnerId.Value, ct).ConfigureAwait(false);

        if (runner == null || runner.Revoked || runner.UserId != owner.UserId)
            throw new AssistantRunRunnerRevokedException();
    }

    private async Task EnsureOwnerIsActiveAsync(RunOwner owner, CancellationToken ct)
    {
        try
        {
            await principals.BuildAsync(owner.UserId, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AssistantUserDisabledException or AssistantUserNotFoundException or AssistantUserNotAPersonException or AssistantUserIdInvalidException)
        {
            throw new AssistantRunUnavailableException("the person it works for is no longer an active user");
        }
    }

    private async Task EnsureOwnerIsMemberAsync(RunOwner owner, CancellationToken ct)
    {
        if (!await membership.IsMemberAsync(owner.UserId, owner.SpaceId, ct).ConfigureAwait(false))
            throw new AssistantRunUnavailableException("the person it works for is no longer a member of this space");
    }

    private async Task EnsureSpaceAllowsAgentsAsync(RunOwner owner, CancellationToken ct)
    {
        var policy = await policies.GetAsync(owner.SpaceId, ct).ConfigureAwait(false);

        if (policy.AgentAccess == Squid.Message.Enums.AiAgents.AgentAccess.Disabled)
            throw new AssistantRunUnavailableException("AI agents are disabled in this space");
    }
}
