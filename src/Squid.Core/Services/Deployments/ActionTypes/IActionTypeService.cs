using Squid.Message.Models.Deployments.ActionTypes;
using Squid.Message.Requests.Deployments.ActionTypes;
using Squid.Message.Response;

namespace Squid.Core.Services.Deployments.ActionTypes;

/// <summary>The step types a caller can choose from, read from the action type specs. Reserved types (no handler) are never answered.</summary>
public interface IActionTypeService : IScopedDependency
{
    /// <summary>One page of the Supported types, in the registry's order, narrowed by the request's category and target kind when set.</summary>
    PagedResult<ActionTypeSummaryDto> List(ListActionTypesRequest request);

    /// <summary>The spec of <paramref name="actionType"/>; null when it is unknown or Reserved.</summary>
    ActionTypeSpec Get(string actionType);
}
