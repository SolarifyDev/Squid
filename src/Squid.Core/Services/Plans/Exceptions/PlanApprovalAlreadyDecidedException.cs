using Squid.Message.Enums.Plans;

namespace Squid.Core.Services.Plans.Exceptions;

/// <summary>The plan's approval was already decided (approved, rejected or consumed by an apply); a decision is made once. Nothing changed.</summary>
public sealed class PlanApprovalAlreadyDecidedException(string planId, PlanApprovalStatus status) : InvalidOperationException($"The plan was already decided ({status}); a decision is made once")
{
    public const string ErrorKind = "PlanApprovalAlreadyDecided";

    public string PlanId { get; } = planId;

    public PlanApprovalStatus Status { get; } = status;
}
