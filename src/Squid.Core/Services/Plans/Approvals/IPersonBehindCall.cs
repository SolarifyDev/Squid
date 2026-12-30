using Squid.Core.Services.AiAgents;

namespace Squid.Core.Services.Plans.Approvals;

/// <summary>
/// Whether a person themself decided what the current call does: they are signed in and call, or they approved the plan that is being applied. For a decision nobody may take in their place. A confirmation in the caller's own
/// fields (<c>confirmedPlanId</c>) does not count, because an AI agent can write it.
/// </summary>
public interface IPersonBehindCall : IScopedDependency
{
    bool IsThere { get; }

    /// <summary>Until it is disposed, what runs was decided by a person before: they approved the plan, or started the work. Only the apply of plans and <c>ActingPersonRunner</c> call it.</summary>
    IDisposable RunApprovedPlan();
}

public sealed class PersonBehindCall(ICallerOriginAccessor origin) : IPersonBehindCall
{
    private bool _runsApprovedPlan;

    public bool IsThere => _runsApprovedPlan || origin.IsInteractiveSession;

    public IDisposable RunApprovedPlan()
    {
        _runsApprovedPlan = true;

        return new Ending(this);
    }

    private sealed class Ending(PersonBehindCall owner) : IDisposable
    {
        public void Dispose() => owner._runsApprovedPlan = false;
    }
}
