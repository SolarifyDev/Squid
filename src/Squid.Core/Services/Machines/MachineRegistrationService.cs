using System.Text.Json;
using System.Security.Cryptography.X509Certificates;
using Squid.Core.Halibut;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Deployments.Environments;
using Squid.Core.Services.Machines.Exceptions;
using Squid.Core.Services.Spaces;
using Squid.Core.Settings.SelfCert;
using Squid.Message.Commands.Machine;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Machines;

public interface IMachineRegistrationService : IScopedDependency
{
    Task<RegisterMachineResponseData> RegisterKubernetesAgentAsync(RegisterKubernetesAgentCommand command, CancellationToken cancellationToken = default);

    Task<RegisterMachineResponseData> RegisterKubernetesApiAsync(RegisterKubernetesApiCommand command, CancellationToken cancellationToken = default);

    Task<RegisterMachineResponseData> RegisterOpenClawAsync(RegisterOpenClawCommand command, CancellationToken cancellationToken = default);

    Task<RegisterMachineResponseData> RegisterSshAsync(RegisterSshCommand command, CancellationToken cancellationToken = default);

    Task<RegisterMachineResponseData> RegisterTentaclePollingAsync(RegisterTentaclePollingCommand command, CancellationToken cancellationToken = default);

    Task<RegisterMachineResponseData> RegisterTentacleListeningAsync(RegisterTentacleListeningCommand command, CancellationToken cancellationToken = default);
}

public partial class MachineRegistrationService : IMachineRegistrationService
{
    private readonly IMachineDataProvider _dataProvider;
    private readonly IMachinePolicyDataProvider _policyDataProvider;
    private readonly IEnvironmentDataProvider _environmentDataProvider;
    private readonly IPollingTrustDistributor _trustDistributor;
    private readonly SelfCertSetting _selfCertSetting;
    private readonly ISpaceReferenceValidator _spaceReferences;
    private readonly Security.IAtRestSecretProtector _protector;
    private readonly Validation.IKubernetesApiTargetValidator _targetValidator;
    private readonly IResourceScopeGuard _scopeGuard;
    private readonly Enrollment.ITargetEnrollmentGate _enrollment;

    // Protector optional: DI supplies the real one so an SSH proxy password is encrypted at rest before
    // the endpoint JSON is persisted. Without one (tests), it is stored as-is (pre-feature behaviour).
    public MachineRegistrationService(
        IMachineDataProvider dataProvider,
        IMachinePolicyDataProvider policyDataProvider,
        IEnvironmentDataProvider environmentDataProvider,
        IPollingTrustDistributor trustDistributor,
        SelfCertSetting selfCertSetting,
        ISpaceReferenceValidator spaceReferences,
        Security.IAtRestSecretProtector protector = null,
        Validation.IKubernetesApiTargetValidator targetValidator = null,
        IResourceScopeGuard scopeGuard = null,
        Enrollment.ITargetEnrollmentGate enrollment = null)
    {
        _scopeGuard = scopeGuard;
        _enrollment = enrollment;
        _dataProvider = dataProvider;
        _policyDataProvider = policyDataProvider;
        _environmentDataProvider = environmentDataProvider;
        _trustDistributor = trustDistributor;
        _selfCertSetting = selfCertSetting;
        _spaceReferences = spaceReferences;
        _protector = protector;
        _targetValidator = targetValidator;
    }

    private async Task EnsureUniqueNameAsync(string name, int spaceId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(name)) return;

        if (await _dataProvider.ExistsByNameAsync(name, spaceId, ct).ConfigureAwait(false))
            throw new MachineNameConflictException(name, spaceId);
    }

    private static Machine BuildMachineDefaults(string name, string roles, string environmentIds, int spaceId, string endpointJson, int? machinePolicyId = null)
    {
        return new Machine
        {
            Name = name,
            IsDisabled = false,
            Roles = roles ?? "[]",
            EnvironmentIds = environmentIds ?? "[]",
            Endpoint = endpointJson,
            SpaceId = spaceId,
            Slug = $"machine-{Guid.NewGuid():N}",
            MachinePolicyId = machinePolicyId
        };
    }

    // Registration is called by scripts in the field: an id that matches nothing is stored as it always was, one of another space is refused.
    private async Task EnsureReferencesNotInOtherSpaceAsync(Machine machine, CancellationToken ct)
    {
        foreach (var (kind, ids) in MachineReferences.Of(machine))
            await _spaceReferences.EnsureNoneInOtherSpaceAsync(machine.SpaceId, kind, ids, [], ct).ConfigureAwait(false);
    }

    // Re-registering updates the agent's existing machine, so the caller must be acting in that machine's space. A registration presenting an
    // enrollment ticket creates a new machine, or updates only the one its ticket enrolled.
    private async Task EnsureExistingMachineInCallersSpaceAsync(Machine existing, CancellationToken ct)
    {
        _enrollment?.EnsureRegistersOwnMachine(existing);

        if (existing == null) return;

        if (_scopeGuard != null) await _scopeGuard.EnsureAsync(existing.SpaceId, [], ct).ConfigureAwait(false);
    }

    private async Task<string> ResolveEnvironmentIdsAsync(string environmentNames, int spaceId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(environmentNames))
            return "[]";

        var names = environmentNames
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToList();

        if (names.Count == 0)
            return "[]";

        var environments = await _environmentDataProvider.GetEnvironmentsByNamesAsync(names, spaceId, ct).ConfigureAwait(false);

        // Named environments only become ids here: a scoped caller may register a machine only into environments in their scope.
        if (_scopeGuard != null) await _scopeGuard.EnsureAsync(spaceId, environments.Select(e => new ResourceScopeTarget(EnvironmentId: e.Id)).ToList(), ct).ConfigureAwait(false);

        return JsonSerializer.Serialize(environments.Select(e => e.Id).ToList());
    }

    // An agent registering again updates its roles and environments as it names them, unless it presents the enrollment ticket that enrolled it:
    // then they stay as they are (the ticket bound them once; renamed or deleted environments must not move the target).
    private void ReRegisterPlacement(Machine existing, string serializedRoles, string environmentNames, string resolvedEnvironmentIds)
    {
        if (_enrollment?.KeepsPlacement == true) return;

        existing.Roles = serializedRoles ?? existing.Roles;
        existing.EnvironmentIds = ReRegisteredEnvironmentIds(existing, environmentNames, resolvedEnvironmentIds);
    }

    // Agents register again on every start. When a named environment is not found (renamed, deleted, or in another space than the one the agent
    // names), keep what the machine has rather than silently leaving it in fewer environments, where deployments stop finding it.
    private static string ReRegisteredEnvironmentIds(Machine existing, string environmentNames, string resolvedEnvironmentIds)
    {
        var requested = (environmentNames ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct(StringComparer.OrdinalIgnoreCase).Count();
        var found = JsonSerializer.Deserialize<List<int>>(resolvedEnvironmentIds).Count;

        if (found >= requested) return resolvedEnvironmentIds;

        Log.Warning("Machine {MachineName} re-registered naming environments {EnvironmentNames}, {Found} of {Requested} found in its space; keeping its environments {EnvironmentIds}", existing.Name, environmentNames, found, requested, existing.EnvironmentIds);

        return existing.EnvironmentIds;
    }

    private static string SerializeRolesFromCsv(string csvRoles)
    {
        if (string.IsNullOrWhiteSpace(csvRoles)) return null;

        var roles = csvRoles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();

        return JsonSerializer.Serialize(roles);
    }

    // A machine naming no policy gets the default policy of its own space.
    private async Task AssignDefaultPolicyAsync(Machine machine, CancellationToken cancellationToken)
    {
        if (machine.MachinePolicyId != null) return;

        var defaultPolicy = await _policyDataProvider.GetDefaultAsync(machine.SpaceId, cancellationToken).ConfigureAwait(false);

        if (defaultPolicy == null) return;

        machine.MachinePolicyId = defaultPolicy.Id;
    }

    private string GetServerThumbprint()
    {
        var certBytes = Convert.FromBase64String(_selfCertSetting.Base64);
        using var cert = X509CertificateLoader.LoadPkcs12(certBytes, _selfCertSetting.Password);

        return cert.Thumbprint;
    }
}
