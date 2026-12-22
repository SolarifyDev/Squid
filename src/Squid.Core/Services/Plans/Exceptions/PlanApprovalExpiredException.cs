namespace Squid.Core.Services.Plans.Exceptions;

/// <summary>The plan's token expired, so its approval can no longer be decided. Nothing changed; preview the plan again.</summary>
public sealed class PlanApprovalExpiredException(string planId) : InvalidOperationException("The plan has expired, so it can no longer be approved or rejected; preview it again")
{
    public const string ErrorKind = "PlanApprovalExpired";

    public string PlanId { get; } = planId;
}
