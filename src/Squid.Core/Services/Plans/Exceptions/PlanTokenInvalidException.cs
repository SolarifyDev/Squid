namespace Squid.Core.Services.Plans.Exceptions;

/// <summary>
/// The plan token is malformed, of another version, not signed by this server, or not issued to this caller and space. The message never says
/// which, so the answer cannot be used to probe tokens. The cure is a new plan.
/// </summary>
public sealed class PlanTokenInvalidException() : InvalidOperationException("The plan token is not valid for this caller; create a new plan")
{
    public const string ErrorKind = "PlanTokenInvalid";
}
