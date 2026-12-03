namespace Squid.Core.Services.Plans.Exceptions;

/// <summary>The plan token was valid but its lifetime is over; the cure is a new plan, whose preview shows the resources as they are now.</summary>
public sealed class PlanExpiredException(DateTimeOffset expiredAt) : InvalidOperationException($"The plan expired at {expiredAt:O}; create a new plan")
{
    public const string ErrorKind = "PlanExpired";

    public DateTimeOffset ExpiredAt { get; } = expiredAt;
}
