namespace Squid.Core.Services.Plans.Exceptions;

/// <summary>
/// Another apply of the same plan token is running (it holds the token's lock). Nothing ran. Once it finishes, or once its lock expires because
/// it died, applying the token again resumes the plan: operations already applied answer their first result instead of running twice.
/// </summary>
public sealed class PlanApplyInProgressException(string planId) : InvalidOperationException($"Plan {planId} is being applied by another call; wait for it, then apply the plan again to resume it if it did not finish")
{
    public const string ErrorKind = "PlanApplyInProgress";

    public const int RetryAfterSeconds = 5;

    public string PlanId { get; } = planId;
}
