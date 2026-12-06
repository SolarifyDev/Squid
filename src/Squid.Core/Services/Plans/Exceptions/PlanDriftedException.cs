namespace Squid.Core.Services.Plans.Exceptions;

/// <summary>
/// A resource the plan names changed (or appeared, or went away) since the preview, so the preview no longer describes what applying would do.
/// The token carries only a hash of the state, so which resource changed is not known here: a new preview shows the resources as they are now.
/// </summary>
public sealed class PlanDriftedException() : InvalidOperationException("A resource the plan names changed since it was previewed; create a new plan to see it as it is now")
{
    public const string ErrorKind = "PlanDrifted";
}
