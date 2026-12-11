using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Deployments.Variables.Exceptions;

/// <summary>Thrown when a variable set does not exist (in the request's space, where the lookup is space-bound). Its message is the one legacy routes have always answered with.</summary>
public sealed class VariableSetNotFoundException(int variableSetId) : InvalidOperationException($"VariableSet {variableSetId} not found"), IResourceNotFoundException
{
    public int VariableSetId { get; } = variableSetId;
}
