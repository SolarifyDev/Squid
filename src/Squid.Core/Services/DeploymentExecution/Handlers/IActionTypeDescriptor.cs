using Squid.Message.Models.Deployments.ActionTypes;

namespace Squid.Core.Services.DeploymentExecution.Handlers;

/// <summary>
/// Describes one action type: the sibling of <see cref="IActionHandler"/> that says what the handler reads. Every handler has exactly one
/// descriptor; an action type constant without a handler has a <c>Reserved</c> one. Guard tests keep the two in step.
/// </summary>
public interface IActionTypeDescriptor : ISingletonDependency
{
    ActionTypeSpec Spec { get; }
}
