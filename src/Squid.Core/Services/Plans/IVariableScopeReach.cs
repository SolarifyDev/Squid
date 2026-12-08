using Squid.Message.Enums;

namespace Squid.Core.Services.Plans;

/// <summary>
/// The environments variables scoped with <paramref name="scopes"/> reach in a space, matched exactly as a deployment matches them
/// (<c>VariableScopeEvaluator</c>: an environment or machine by id or by name, case-insensitively; a target tag by the tags a machine carries):
/// an environment scope reaches that environment, a machine scope the machine's environments, a target-tag scope the environments of every
/// machine of the space carrying the tag. A channel, action or process scope reaches none; an unscoped variable is left out on purpose.
/// </summary>
public interface IVariableScopeReach : IScopedDependency
{
    Task<IReadOnlyCollection<int>> EnvironmentIdsAsync(int spaceId, IReadOnlyCollection<(VariableScopeType Type, string Value)> scopes, CancellationToken ct);
}
