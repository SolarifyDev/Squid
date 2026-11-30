using System.Text.Json;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Account.Exceptions;
using Squid.Core.Services.Deployments.Usage;
using Squid.Core.Services.Machines.Connectivity;
using Squid.Core.Settings.Machines;
using Squid.Message.Commands.Deployments.Account;
using Squid.Message.Enums;
using Squid.Message.Models.Connectivity;

namespace Squid.Core.Services.Deployments.Account.Testing;

/// <summary>
/// "Test connection" for accounts. A credential that can be proven on its own is handed to the tester for its type, bounded
/// by <see cref="AccountConnectionTestSetting.Timeout"/>. One that can only be proven by the cluster or gateway it logs in
/// to (a token, a password) says so, and the targets that use the account can be tested instead.
/// </summary>
public interface IAccountConnectionTester : IScopedDependency
{
    Task<ConnectionTestResult> TestDraftAsync(TestDeploymentAccountCommand command, CancellationToken ct);

    Task<ConnectionTestResult> TestSavedAsync(TestSavedDeploymentAccountCommand command, CancellationToken ct);

    Task<List<TargetConnectionTestResult>> TestTargetsAsync(TestDeploymentAccountTargetsCommand command, CancellationToken ct);
}

public class AccountConnectionTester(IEnumerable<IAccountCredentialTester> testers, IDeploymentAccountDataProvider accounts, IResourceUsageFinder usageFinder, ITargetConnectionTester targetTester, AccountConnectionTestSetting setting) : IAccountConnectionTester
{
    public async Task<ConnectionTestResult> TestDraftAsync(TestDeploymentAccountCommand command, CancellationToken ct)
    {
        var result = await RunAsync(command.AccountType, DeploymentAccountCredentialsConverter.Deserialize(command.AccountType, command.Credentials), ct).ConfigureAwait(false);

        return WithWhitespaceNote(result, Untrimmed(command.AccountType, command.Credentials));
    }

    // Unsaved edits are applied the way saving them would apply them, so secrets the edit leaves out come from the saved account.
    public async Task<ConnectionTestResult> TestSavedAsync(TestSavedDeploymentAccountCommand command, CancellationToken ct)
    {
        var account = await LoadAsync(command.AccountId, command.SpaceId, ct).ConfigureAwait(false);
        var accountType = command.AccountType == AccountType.None ? account.AccountType : command.AccountType;

        var credentials = DeploymentAccountCredentialsMerger.Merge(account.AccountType, account.Credentials, accountType, command.Credentials, command.ClearCredentialFields);

        var result = await RunAsync(accountType, credentials, ct).ConfigureAwait(false);

        return WithWhitespaceNote(result, Untrimmed(account.AccountType, StoredJson(account.Credentials)).Union(Untrimmed(accountType, command.Credentials)).ToList());
    }

    public async Task<List<TargetConnectionTestResult>> TestTargetsAsync(TestDeploymentAccountTargetsCommand command, CancellationToken ct)
    {
        await LoadAsync(command.AccountId, command.SpaceId, ct).ConfigureAwait(false);

        var usages = await usageFinder.FindAccountUsagesAsync(new[] { command.AccountId }, ct).ConfigureAwait(false);
        var results = new List<TargetConnectionTestResult>();

        foreach (var target in usages.Where(u => u.UsedByKind == ResourceUsageFinder.DeploymentTarget))
            results.Add(new TargetConnectionTestResult { MachineId = target.UsedById, MachineName = target.UsedByName, Result = await targetTester.TestSavedAsync(target.UsedById, command.SpaceId, ct).ConfigureAwait(false) });

        return results;
    }

    private async Task<ConnectionTestResult> RunAsync(AccountType accountType, object credentials, CancellationToken ct)
    {
        var tester = testers.FirstOrDefault(t => t.CanTest(accountType));

        if (tester == null) return Unverifiable(accountType);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(setting.Timeout);

        try
        {
            return await tester.TestAsync(credentials, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return CredentialTestResults.Failed($"The sign-in service did not answer within {setting.TimeoutSeconds} seconds: check the network and the proxy.");
        }
        catch (HttpRequestException ex)
        {
            return CredentialTestResults.Failed($"The sign-in service could not be reached: {ex.Message}", ex.Message);
        }
    }

    // Whitespace around a pasted key, ID or ARN is ignored wherever it is used; the test says so, so the account can be saved without it.
    private static ConnectionTestResult WithWhitespaceNote(ConnectionTestResult result, IReadOnlyCollection<string> fields)
    {
        if (fields.Count == 0) return result;

        return result with { Cause = $"{result.Cause} Note: {string.Join(", ", fields)} had leading or trailing whitespace (a space, tab, line break or non-breaking space), which is never part of such a value, so Squid ignored it. Save the account to store the value without it." };
    }

    private static IReadOnlyList<string> Untrimmed(AccountType accountType, JsonElement? json) => CredentialFieldTrimming.FieldsWithSurroundingWhitespace(DeploymentAccountCredentialsConverter.GetCredentialsType(accountType), json);

    private static JsonElement? StoredJson(string json) => string.IsNullOrEmpty(json) ? null : JsonDocument.Parse(json).RootElement;

    private static ConnectionTestResult Unverifiable(AccountType accountType) => new()
    {
        Successful = false,
        Verifiable = false,
        Cause = accountType switch
        {
            AccountType.Token or AccountType.UsernamePassword => $"A {accountType} account can only be proven by a cluster that accepts it, so it cannot be tested on its own. Test the targets that use this account instead.",
            AccountType.OpenClawGateway => "An OpenClaw gateway account is proven by pinging its gateway, whose address is set on the target. Test the targets that use this account instead.",
            _ => $"A {accountType} account cannot be tested."
        },
        Output = string.Empty,
        CheckedAt = DateTimeOffset.UtcNow
    };

    private async Task<DeploymentAccount> LoadAsync(int accountId, int spaceId, CancellationToken ct)
    {
        var account = await accounts.GetAccountByIdAsync(accountId, ct).ConfigureAwait(false);

        if (account == null || account.SpaceId != spaceId)
            throw new DeploymentAccountNotFoundException(accountId);

        return account;
    }
}
