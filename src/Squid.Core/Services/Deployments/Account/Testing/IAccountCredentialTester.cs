using Squid.Message.Enums;
using Squid.Message.Models.Connectivity;

namespace Squid.Core.Services.Deployments.Account.Testing;

/// <summary>
/// Proves one kind of credential on its own, without a deployment target: asks the cloud's sign-in service who the
/// credential is, or checks that a key opens and matches. Never logs or returns a secret.
/// </summary>
public interface IAccountCredentialTester : IScopedDependency
{
    bool CanTest(AccountType accountType);

    Task<ConnectionTestResult> TestAsync(object credentials, CancellationToken ct);
}

internal static class CredentialTestResults
{
    public static ConnectionTestResult Passed(string cause, string identity = null, string output = null) => new() { Successful = true, Cause = cause, Identity = identity, Output = output ?? string.Empty, CheckedAt = DateTimeOffset.UtcNow };

    public static ConnectionTestResult Failed(string cause, string output = null) => new() { Successful = false, Cause = cause, Output = output ?? string.Empty, CheckedAt = DateTimeOffset.UtcNow };
}
