using Squid.Core.Services.Common.Exceptions;

namespace Squid.Core.Services.Machines.Exceptions;

/// <summary>
/// Thrown when a machine policy id names no policy. Not named by the <c>GlobalExceptionFilter</c>, so legacy routes answer it with code 500
/// as they always have; canonical routes answer it with 404.
/// </summary>
public sealed class MachinePolicyNotFoundException(int machinePolicyId) : InvalidOperationException($"MachinePolicy {machinePolicyId} not found"), IResourceNotFoundException
{
    public int MachinePolicyId { get; } = machinePolicyId;
}
