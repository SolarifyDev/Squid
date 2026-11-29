using FluentValidation;
using FluentValidation.Results;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Deployments.Certificates;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;

namespace Squid.Core.Services.Machines.Validation;

/// <summary>
/// Checks a Kubernetes API target's connection settings before they are saved — by registration and by an edit alike.
/// Throws a <see cref="ValidationException"/> listing every problem by field. Only writes are checked: a target saved
/// before these checks existed still loads and deploys as it did.
/// </summary>
public interface IKubernetesApiTargetValidator : IScopedDependency
{
    Task ValidateAsync(KubernetesApiEndpointDto endpoint, int spaceId, IReadOnlyCollection<int> environmentIds, CancellationToken ct);
}

public class KubernetesApiTargetValidator(IDeploymentAccountDataProvider accountDataProvider, ICertificateDataProvider certificateDataProvider) : IKubernetesApiTargetValidator
{
    public async Task ValidateAsync(KubernetesApiEndpointDto endpoint, int spaceId, IReadOnlyCollection<int> environmentIds, CancellationToken ct)
    {
        var failures = new List<ValidationFailure>();
        var references = endpoint.ResourceReferences ?? new();

        failures.AddRange(KubernetesApiTargetRules.CheckClusterUrl(endpoint.ClusterUrl, endpoint.ProviderType));
        failures.AddRange(KubernetesApiTargetRules.CheckProviderConfig(endpoint));
        failures.AddRange(KubernetesApiTargetRules.CheckProxy(endpoint.Proxy));
        failures.AddRange(KubernetesApiTargetRules.CheckHasIdentity(endpoint, references.Any(r => r.Type is EndpointResourceType.AuthenticationAccount or EndpointResourceType.ClientCertificate)));
        failures.AddRange(await CheckAccountAsync(endpoint, references, spaceId, environmentIds, ct).ConfigureAwait(false));
        failures.AddRange(await CheckCertificatesAsync(references, spaceId, ct).ConfigureAwait(false));

        if (failures.Count > 0)
            throw new ValidationException(failures);
    }

    private async Task<List<ValidationFailure>> CheckAccountAsync(KubernetesApiEndpointDto endpoint, List<EndpointResourceReference> references, int spaceId, IReadOnlyCollection<int> environmentIds, CancellationToken ct)
    {
        var accountId = references.FirstOrDefault(r => r.Type == EndpointResourceType.AuthenticationAccount)?.ResourceId;

        if (accountId == null) return KubernetesApiTargetRules.CheckClusterUrlSupplier(endpoint.ClusterUrl, endpoint.ProviderType, null).ToList();

        var account = await accountDataProvider.GetAccountByIdAsync(accountId.Value, ct).ConfigureAwait(false);

        if (account == null || account.SpaceId != spaceId)
            return new() { KubernetesApiTargetRules.Failure("ResourceReferences", $"Account {accountId} does not exist in this space.") };

        var failures = KubernetesApiTargetRules.CheckAccountType(account.AccountType, endpoint.ProviderType).ToList();

        failures.AddRange(KubernetesApiTargetRules.CheckClusterUrlSupplier(endpoint.ClusterUrl, endpoint.ProviderType, account.AccountType));
        failures.AddRange(CheckAccountEnvironments(account, environmentIds));

        return failures;
    }

    // An account limited to some environments may only be used by a target whose environments are all among them.
    private static IEnumerable<ValidationFailure> CheckAccountEnvironments(DeploymentAccount account, IReadOnlyCollection<int> environmentIds)
    {
        var allowed = DeploymentAccountService.DeserializeEnvironmentIds(account.EnvironmentIds);

        if (allowed.Count == 0 || environmentIds == null) yield break;

        var outside = environmentIds.Except(allowed).ToList();

        if (outside.Count > 0)
            yield return KubernetesApiTargetRules.Failure("EnvironmentIds", $"Account '{account.Name}' is not available in environment(s) {string.Join(", ", outside)}. Add them to the account's environments or choose another account.");
    }

    private async Task<List<ValidationFailure>> CheckCertificatesAsync(List<EndpointResourceReference> references, int spaceId, CancellationToken ct)
    {
        var failures = new List<ValidationFailure>();

        foreach (var reference in references.Where(r => r.Type is EndpointResourceType.ClientCertificate or EndpointResourceType.ClusterCertificate))
        {
            var certificate = await certificateDataProvider.GetCertificateByIdAsync(reference.ResourceId, ct).ConfigureAwait(false);

            if (certificate == null || certificate.SpaceId != spaceId)
                failures.Add(KubernetesApiTargetRules.Failure("ResourceReferences", $"{reference.Type} {reference.ResourceId} does not exist in this space."));
        }

        return failures;
    }
}
