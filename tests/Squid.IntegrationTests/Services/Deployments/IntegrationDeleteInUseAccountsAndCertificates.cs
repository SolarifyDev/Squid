using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Deployments.Account.Exceptions;
using Squid.Core.Services.Deployments.Certificates;
using Squid.Core.Services.Deployments.Certificates.Exceptions;
using Squid.Core.Services.Machines;
using Squid.Message.Commands.Deployments.Account;
using Squid.Message.Commands.Deployments.Certificate;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Machine;

namespace Squid.IntegrationTests.Services.Deployments;

/// <summary>
/// Real Postgres, real DI, through the mediator: deleting an account or certificate that a deployment target, machine
/// policy or certificate variable still uses is refused with every user named, and nothing is deleted; an unused one deletes.
/// </summary>
public class IntegrationDeleteInUseAccountsAndCertificates : IntegrationTestBase<IntegrationDeleteInUseAccountsAndCertificates>
{
    private const int SpaceId = 1;

    public IntegrationDeleteInUseAccountsAndCertificates() : base("DeleteInUseResources", "squid_it_delete_in_use")
    {
    }

    private Task<int> CreateAccountAsync(string name) => Run<IDeploymentAccountService, int>(async service => (await service.CreateAsync(new CreateDeploymentAccountCommand
    {
        SpaceId = SpaceId, Name = name, AccountType = AccountType.Token, Credentials = JsonDocument.Parse("""{"token":"t"}""").RootElement
    }, CancellationToken.None)).DeploymentAccount.Id);

    private Task<int> CreateCertificateAsync(string name) => Run<ICertificateService, int>(async service => (await service.CreateCertificateAsync(new CreateCertificateCommand { SpaceId = SpaceId, Name = name, ValidityDays = 30 }, CancellationToken.None)).Data.Id);

    private Task<int> RegisterTargetAsync(string name, params EndpointResourceReference[] references) => Run<IMachineRegistrationService, int>(async service => (await service.RegisterKubernetesApiAsync(new RegisterKubernetesApiCommand
    {
        SpaceId = SpaceId, MachineName = name, ClusterUrl = "https://kube.example:6443", ResourceReferences = references.ToList()
    })).MachineId);

    // Stored directly: a certificate reference that points at an account id is not something registration would accept.
    private Task InsertTargetAsync(string name, params EndpointResourceReference[] references) => Run<IRepository, IUnitOfWork, int>(async (repository, unitOfWork) =>
    {
        var machine = new Machine { SpaceId = SpaceId, Name = name, Slug = $"machine-{Guid.NewGuid():N}", Roles = "[]", EnvironmentIds = "[]", Endpoint = JsonSerializer.Serialize(new KubernetesApiEndpointDto { CommunicationStyle = "KubernetesApi", ClusterUrl = "https://kube.example", ResourceReferences = references.ToList() }) };

        await repository.InsertAsync(machine);
        await unitOfWork.SaveChangesAsync();

        return machine.Id;
    });

    private Task DeleteAccountsAsync(params int[] ids) => Run<IMediator>(mediator => mediator.SendAsync<DeleteDeploymentAccountsCommand, DeleteDeploymentAccountsResponse>(new DeleteDeploymentAccountsCommand { SpaceId = SpaceId, Ids = ids.ToList() }));

    private Task DeleteCertificatesAsync(params int[] ids) => Run<IMediator>(mediator => mediator.SendAsync<DeleteCertificatesCommand, DeleteCertificatesResponse>(new DeleteCertificatesCommand { SpaceId = SpaceId, Ids = ids.ToList() }));

    private Task<bool> AccountExistsAsync(int id) => Run<IRepository, bool>(repository => repository.QueryNoTracking<DeploymentAccount>(a => a.Id == id).AnyAsync());

    private Task<bool> CertificateExistsAsync(int id) => Run<IRepository, bool>(repository => repository.QueryNoTracking<Certificate>(c => c.Id == id).AnyAsync());

    private static EndpointResourceReference Ref(EndpointResourceType type, int id) => new() { Type = type, ResourceId = id };

    // Stored the way MachinePolicyService stores it: camelCase with enum names.
    private Task<int> CreatePolicyUsingAccountAsync(string name, int accountId) => Run<IRepository, IUnitOfWork, int>(async (repository, unitOfWork) =>
    {
        var updatePolicy = JsonSerializer.Serialize(new MachineUpdatePolicyDto { TentacleUpdateBehavior = AgentUpdateBehavior.Update, TentacleUpdateAccountId = accountId }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, Converters = { new JsonStringEnumConverter() } });
        var policy = new MachinePolicy { SpaceId = SpaceId, Name = name, Description = "", MachineHealthCheckPolicy = "{}", MachineConnectivityPolicy = "{}", MachineCleanupPolicy = "{}", MachineUpdatePolicy = updatePolicy, MachineRpcCallRetryPolicy = "{}", PollingRequestQueueTimeout = "00:10:00", ConnectionRetrySleepInterval = "00:00:01", ConnectionRetryTimeLimit = "00:05:00", ConnectionConnectTimeout = "00:01:00" };

        await repository.InsertAsync(policy);
        await unitOfWork.SaveChangesAsync();

        return policy.Id;
    });

    private Task<int> CreateCertificateVariableAsync(string name, int certificateId) => Run<IRepository, IUnitOfWork, int>(async (repository, unitOfWork) =>
    {
        var set = new VariableSet { SpaceId = SpaceId, Name = "Web app", OwnerType = VariableSetOwnerType.Project, OwnerId = 1, RelatedDocumentIds = "" };
        await repository.InsertAsync(set);
        await unitOfWork.SaveChangesAsync();

        var variable = new Squid.Core.Persistence.Entities.Deployments.Variable { VariableSetId = set.Id, Name = name, Value = certificateId.ToString(), Type = VariableType.Certificate };
        await repository.InsertAsync(variable);
        await unitOfWork.SaveChangesAsync();

        return variable.Id;
    });

    private async Task<TR> Run<T1, T2, TR>(Func<T1, T2, Task<TR>> action)
    {
        await using var scope = CurrentScope.BeginLifetimeScope();
        return await action(scope.Resolve<T1>(), scope.Resolve<T2>());
    }

    [Fact]
    public async Task AccountUsedByATargetAndAPolicy_IsRefused_NamingBoth_AndKept()
    {
        var accountId = await CreateAccountAsync("Cluster token");
        var machineId = await RegisterTargetAsync("k8s-prod", Ref(EndpointResourceType.AuthenticationAccount, accountId));
        var policyId = await CreatePolicyUsingAccountAsync("Upgrade with token", accountId);

        var ex = await Should.ThrowAsync<DeploymentAccountInUseException>(() => DeleteAccountsAsync(accountId));

        ex.Message.ShouldContain($"deployment target 'k8s-prod' (ID {machineId})");
        ex.Message.ShouldContain($"machine policy 'Upgrade with token' (ID {policyId})");
        (await AccountExistsAsync(accountId)).ShouldBeTrue();
    }

    [Fact]
    public async Task DeletingAUsedAndAnUnusedAccountTogether_DeletesNeither()
    {
        var used = await CreateAccountAsync("Used");
        var unused = await CreateAccountAsync("Unused");
        await RegisterTargetAsync("k8s-a", Ref(EndpointResourceType.AuthenticationAccount, used));

        await Should.ThrowAsync<DeploymentAccountInUseException>(() => DeleteAccountsAsync(used, unused));

        (await AccountExistsAsync(unused)).ShouldBeTrue();
    }

    [Fact]
    public async Task UnusedAccount_IsDeleted()
    {
        var accountId = await CreateAccountAsync("Spare");
        await InsertTargetAsync("k8s-b", Ref(EndpointResourceType.ClusterCertificate, accountId));   // same number, different kind of reference

        await DeleteAccountsAsync(accountId);

        (await AccountExistsAsync(accountId)).ShouldBeFalse();
    }

    [Fact]
    public async Task CertificateUsedByATargetAndAVariable_IsRefused_NamingBoth_AndKept()
    {
        var certificateId = await CreateCertificateAsync("Cluster CA");
        var accountId = await CreateAccountAsync("Login");
        var machineId = await RegisterTargetAsync("k8s-ca", Ref(EndpointResourceType.AuthenticationAccount, accountId), Ref(EndpointResourceType.ClusterCertificate, certificateId));
        var variableId = await CreateCertificateVariableAsync("TlsCert", certificateId);

        var ex = await Should.ThrowAsync<CertificateInUseException>(() => DeleteCertificatesAsync(certificateId));

        ex.Message.ShouldContain($"deployment target 'k8s-ca' (ID {machineId})");
        ex.Message.ShouldContain($"variable 'TlsCert (variable set Web app)' (ID {variableId})");
        (await CertificateExistsAsync(certificateId)).ShouldBeTrue();
    }

    [Fact]
    public async Task UnusedCertificate_IsDeleted()
    {
        var certificateId = await CreateCertificateAsync("Spare cert");

        await DeleteCertificatesAsync(certificateId);

        (await CertificateExistsAsync(certificateId)).ShouldBeFalse();
    }
}
