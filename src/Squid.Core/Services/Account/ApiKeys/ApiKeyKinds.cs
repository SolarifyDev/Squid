using Squid.Core.Services.Machines;
using Squid.Message.Constants;
using Squid.Message.Enums.Account;

namespace Squid.Core.Services.Account.ApiKeys;

/// <summary>
/// Which keys are bootstrap keys: the internal user's keys carrying one of the install-script descriptions. The migration that backfills
/// <c>kind</c> uses the same owner and literals; <c>ApiKeyKindsTests</c> fails if they drift.
/// </summary>
public static class ApiKeyKinds
{
    public static readonly string[] BootstrapDescriptions = [MachineScriptService.TentacleBootstrapKeyDescription, MachineScriptService.KubernetesAgentBootstrapKeyDescription];

    /// <summary>Bootstrap for the internal user's install-script keys, whatever is asked for; otherwise <paramref name="requested"/>.</summary>
    public static ApiKeyKind Resolve(int userId, string description, ApiKeyKind requested) => userId == CurrentUsers.InternalUser.Id && BootstrapDescriptions.Contains(description) ? ApiKeyKind.Bootstrap : requested;
}
