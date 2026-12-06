namespace Squid.Core.Services.Plans;

/// <summary>
/// Which commands a plan can hold: the one answer the AI-agent gate, the preview and the OpenAPI document all read. A command is plannable when
/// a canonical operation binds it from a request (the operation binder can build it) and it is not <c>[NotPlannable]</c>. Implemented by the API,
/// which owns the route table the binder reads.
/// </summary>
public interface IPlannableOperations
{
    /// <summary>Why a plan cannot hold a command of <paramref name="messageType"/>; null when it can.</summary>
    string WhyNotPlannable(Type messageType);
}

/// <summary>What a command declares about being planned, read by <see cref="IPlannableOperations"/> and by the preview alike.</summary>
public static class PlannableMessages
{
    /// <summary>The reason a command declares it cannot be planned (<c>[NotPlannable]</c>); null when it declares none.</summary>
    public static string DeclaredReason(Type messageType) => messageType.GetCustomAttribute<Squid.Message.Attributes.NotPlannableAttribute>(true)?.Reason;
}

/// <summary>The fallback of a host without a route table: a command is plannable unless it declares otherwise. Never the API's answer.</summary>
public sealed class DeclaredPlannableOperations : IPlannableOperations
{
    public string WhyNotPlannable(Type messageType) => PlannableMessages.DeclaredReason(messageType);
}
