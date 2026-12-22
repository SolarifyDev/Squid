using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Assistant.Writes;

/// <summary>
/// What the in-product assistant may apply: the operations of a plan it may apply (by canonical operation id), and never in a protected environment.
/// Asked at preview (to tell the model it cannot apply a plan) and again at apply (which refuses). It knows nothing of plans or requests.
/// </summary>
public interface IAssistantWritePolicy : ISingletonDependency
{
    /// <summary>Throws <see cref="Exceptions.AssistantOperationNotAllowedException"/> when <paramref name="operationId"/> is not one the assistant may apply, and <see cref="Exceptions.AssistantProtectedEnvironmentException"/> when it touches one of <paramref name="protectedEnvironments"/>.</summary>
    void EnsureMayApply(string operationId, IReadOnlyCollection<PlanRiskReasonDto> protectedEnvironments);
}

/// <inheritdoc cref="IAssistantWritePolicy"/>
public sealed class AssistantWritePolicy : IAssistantWritePolicy
{
    private readonly IReadOnlyCollection<string> _allowed;

    /// <summary>The policy the container builds: <see cref="AllowedOperationIds"/>.</summary>
    public AssistantWritePolicy() => _allowed = AllowedOperationIds;

    private AssistantWritePolicy(IReadOnlyCollection<string> allowed) => _allowed = allowed;

    /// <summary>The same rules over another set of operations, for a test that exercises the gate with operations it can run cheaply. Not for production: the container never builds one.</summary>
    public static AssistantWritePolicy Allowing(IEnumerable<string> operationIds) => new(operationIds.ToList());

    /// <summary>The operations the assistant may apply: deploying an existing release (<c>CreateDeploymentCommand</c> on <c>POST /deployments</c>). Widening this is a product decision; a test pins it.</summary>
    public static readonly IReadOnlyCollection<string> AllowedOperationIds = ["Deployment_CreateDeployment"];

    public void EnsureMayApply(string operationId, IReadOnlyCollection<PlanRiskReasonDto> protectedEnvironments)
    {
        if (!_allowed.Contains(operationId, StringComparer.Ordinal))
            throw new Exceptions.AssistantOperationNotAllowedException(operationId);

        if (protectedEnvironments.FirstOrDefault() is { } protectedOne)
            throw new Exceptions.AssistantProtectedEnvironmentException(operationId, protectedOne.EnvironmentName);
    }
}
