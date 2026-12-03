using Squid.Core.Services.Plans;

namespace Squid.Api.Plans;

/// <summary>
/// <see cref="IPlannableOperations"/> over the canonical route table the operation binder binds from: a command is plannable when some canonical
/// operation binds it from a request and it is not <c>[NotPlannable]</c>. A command only a legacy route sends, or one whose action builds the
/// message itself, has nothing a plan could name.
/// </summary>
public sealed class PlannableOperations(CanonicalOperations operations) : IPlannableOperations
{
    public string WhyNotPlannable(Type messageType)
    {
        if (PlannableMessages.DeclaredReason(messageType) is { } declared) return declared;

        return operations.BindableFrom(messageType) == null ? "no canonical operation binds it from a request, so a plan cannot name it" : null;
    }
}
