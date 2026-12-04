using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;

namespace Squid.Core.Services.Deployments.ActionTypes;

/// <summary>The step types a caller can choose from, read from the action type specs. Reserved types (no handler) are never answered.</summary>
public interface IActionTypeService : IScopedDependency
{
    /// <summary>The Supported types, in the registry's order, narrowed by <paramref name="category"/> and <paramref name="targetKind"/> when set.</summary>
    List<ActionTypeSummaryDto> List(ActionTypeCategory? category, ActionTargetKind? targetKind);

    /// <summary>The spec of <paramref name="actionType"/>; null when it is unknown or Reserved.</summary>
    ActionTypeSpec Get(string actionType);
}
