using Squid.Message.Commands.Plans;
using Squid.Message.Models.Plans;
using Squid.Message.Requests.Plans;

namespace Squid.Core.Services.Plans;

/// <summary>Plans: previews of a batch of operations, each sent through the whole pipe as the caller and stopped right before its handler, and their application.</summary>
public interface IPlanService : IScopedDependency
{
    /// <summary>Previews every operation in order and, when none is blocked, issues a token that binds the caller, the request and the current state. Writes nothing.</summary>
    Task<PlanDto> PreviewAsync(CreatePlanRequest request, CancellationToken ct);

    /// <summary>
    /// Applies a previewed plan once its token checks out (valid for the caller, the request unchanged, the state unchanged, confirmed when it
    /// must be, never applied before), running every operation in order as its own submitted call; stops at the first failure and undoes nothing.
    /// </summary>
    Task<ApplyPlanResultDto> ApplyAsync(ApplyPlanCommand command, CancellationToken ct);
}
