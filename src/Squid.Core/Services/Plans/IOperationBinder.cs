using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans;

/// <summary>
/// Binds an operation of a plan to the Mediator message its canonical route sends, by the same rules the route binds a request with: the body
/// read as the message, then every route value merged over it. A reference to an earlier result binds to a placeholder. Implemented by the API,
/// which owns the route table; refuses an operation it cannot bind with <see cref="Exceptions.PlanOperationRejectedException"/>.
/// </summary>
public interface IOperationBinder
{
    BoundOperation Bind(PlanOperationDto operation);
}
