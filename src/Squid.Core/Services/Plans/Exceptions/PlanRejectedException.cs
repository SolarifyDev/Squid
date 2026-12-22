namespace Squid.Core.Services.Plans.Exceptions;

/// <summary>The person the plan was previewed under rejected it. No confirmation of the caller's own can override that: nothing ran; preview the plan again to ask afresh.</summary>
public sealed class PlanRejectedException(string planId) : InvalidOperationException($"Plan {planId} was rejected by the person it was previewed for; it cannot be applied. Preview the plan again if it should still be done")
{
    public const string ErrorKind = "PlanRejected";

    public string PlanId { get; } = planId;
}
