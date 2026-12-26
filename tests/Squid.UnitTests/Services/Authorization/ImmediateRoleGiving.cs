using Squid.Core.Services.Authorization;

namespace Squid.UnitTests.Services.Authorization;

/// <summary>Runs the change where there is no database; the transaction itself is tested on one in <c>RoleGivingIntegrationTests</c>.</summary>
internal sealed class ImmediateRoleGiving : IRoleGivingTransaction
{
    public Task AcquireLockAsync(CancellationToken ct) => Task.CompletedTask;

    public Task<T> RunAsync<T>(Func<Task<T>> change, CancellationToken ct) => change();
}
