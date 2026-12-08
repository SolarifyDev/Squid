namespace Squid.Core.Services.Plans.Exceptions;

/// <summary>The apply did not send exactly the operations (and space) that were previewed for its token; send the previewed request again, or plan the new one.</summary>
public sealed class PlanRequestMismatchException() : InvalidOperationException("The request differs from the one the plan was previewed for; send the previewed operations unchanged, or create a new plan")
{
    public const string ErrorKind = "PlanRequestMismatch";
}
