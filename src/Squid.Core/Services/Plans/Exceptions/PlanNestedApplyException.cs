namespace Squid.Core.Services.Plans.Exceptions;

/// <summary>An operation of a plan tried to apply a plan. Applying is not plannable, so a preview blocks it; this refuses it if it is ever sent anyway.</summary>
public sealed class PlanNestedApplyException() : InvalidOperationException("A plan cannot apply another plan; put that plan's operations in this one instead")
{
}
