using System.Text.Json;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Security;
using Squid.Message.Commands.Deployments.Account;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Models.Events;
using Squid.Message.Requests.Machines;

namespace Squid.IntegrationTests.Services.Machines;

/// <summary>
/// Real Postgres, real DI, through the mediator: Kubernetes API targets are checked on registration and on edit by the
/// same rules (account exists, fits the cluster type and the target's environments; cloud settings complete), an edit
/// keeps what it does not send (the proxy password included), records a readable change list, and a target saved
/// before the checks still loads and can be renamed.
/// </summary>
[Collection("EventsAudit")]
public class IntegrationKubernetesApiTargetEdit : IntegrationTestBase<IntegrationKubernetesApiTargetEdit>
{
    private const int SpaceId = 880;

    public IntegrationKubernetesApiTargetEdit() : base("KubernetesApiTargetEdit", "squid_it_k8s_target_edit")
    {
    }

    private Task<int> CreateAccountAsync(AccountType type, string credentials, List<int> environmentIds = null) => Run<IDeploymentAccountService, int>(async service => (await service.CreateAsync(new CreateDeploymentAccountCommand
    {
        SpaceId = SpaceId, Name = $"acc-{Guid.NewGuid():N}", AccountType = type, Credentials = JsonDocument.Parse(credentials).RootElement, EnvironmentIds = environmentIds
    }, CancellationToken.None)).DeploymentAccount.Id);

    private static List<EndpointResourceReference> AccountRef(int id) => new() { new EndpointResourceReference { Type = EndpointResourceType.AuthenticationAccount, ResourceId = id } };

    private Task<RegisterMachineResponse> RegisterAsync(RegisterKubernetesApiCommand command) => Run<IMediator, RegisterMachineResponse>(mediator => mediator.SendAsync<RegisterKubernetesApiCommand, RegisterMachineResponse>(command));

    private Task<UpdateMachineResponse> UpdateAsync(UpdateMachineCommand command) => Run<IMediator, UpdateMachineResponse>(mediator => mediator.SendAsync<UpdateMachineCommand, UpdateMachineResponse>(command));

    private Task<Machine> LoadAsync(int id) => Run<IRepository, Machine>(repository => repository.QueryNoTracking<Machine>(m => m.Id == id).SingleAsync());

    private static KubernetesApiEndpointDto EndpointOf(Machine machine) => JsonSerializer.Deserialize<KubernetesApiEndpointDto>(machine.Endpoint);

    private async Task<int> CreateCertificateAsync()
    {
        var certificate = new Certificate { SpaceId = SpaceId, Name = $"ca-{Guid.NewGuid():N}", CertificateData = "x", Thumbprint = Guid.NewGuid().ToString("N") };

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) => { await repository.InsertAsync(certificate); await unitOfWork.SaveChangesAsync(); });

        return certificate.Id;
    }

    private async Task<int> RegisterTokenTargetAsync(string name, KubernetesApiEndpointProxyConfig proxy = null)
    {
        var accountId = await CreateAccountAsync(AccountType.Token, """{"token":"t"}""");

        return (await RegisterAsync(new RegisterKubernetesApiCommand { SpaceId = SpaceId, MachineName = name, ClusterUrl = "https://kube.example:6443", EnvironmentIds = new() { 1 }, ResourceReferences = AccountRef(accountId), Proxy = proxy })).Data.MachineId;
    }

    [Fact]
    public async Task Register_WithAMissingAccount_IsRefusedOnTheReferenceField_AndNothingIsSaved()
    {
        var ex = await Should.ThrowAsync<ValidationException>(() => RegisterAsync(new RegisterKubernetesApiCommand { SpaceId = SpaceId, MachineName = "ghost", ClusterUrl = "https://kube.example", ResourceReferences = AccountRef(999999) }));

        ex.Errors.ShouldContain(e => e.PropertyName == "ResourceReferences" && e.ErrorMessage.Contains("999999"));
        (await Run<IRepository, bool>(r => r.QueryNoTracking<Machine>(m => m.Name == "ghost").AnyAsync())).ShouldBeFalse();
    }

    [Fact]
    public async Task Register_AwsAccountOnAPlainCluster_IsRefusedOnTheClusterType()
    {
        var accountId = await CreateAccountAsync(AccountType.AmazonWebServicesAccount, """{"accessKey":"AKIA","secretKey":"s"}""");

        var ex = await Should.ThrowAsync<ValidationException>(() => RegisterAsync(new RegisterKubernetesApiCommand { SpaceId = SpaceId, MachineName = "aws-plain", ClusterUrl = "https://kube.example", ResourceReferences = AccountRef(accountId) }));

        ex.Errors.ShouldContain(e => e.PropertyName == "ProviderType");
    }

    [Fact]
    public async Task Register_Eks_WithTheRegionLeftOut_OnAnEksUrl_IsAccepted_AndLeftForTheDeploymentToRead()
    {
        var accountId = await CreateAccountAsync(AccountType.AmazonWebServicesAccount, """{"accessKey":"AKIA","secretKey":"s"}""");

        var id = (await RegisterAsync(new RegisterKubernetesApiCommand
        {
            SpaceId = SpaceId, MachineName = "eks", ClusterUrl = "https://ABC123.gr7.eu-west-1.eks.amazonaws.com", ProviderType = KubernetesApiEndpointProviderType.AwsEks,
            ProviderConfig = """{"clusterName":"prod"}""", ResourceReferences = AccountRef(accountId)
        })).Data.MachineId;

        JsonSerializer.Deserialize<KubernetesApiAwsEksConfig>(EndpointOf(await LoadAsync(id)).ProviderConfig).Region.ShouldBeNull();
    }

    [Fact]
    public async Task Register_Eks_WithTheRegionLeftOut_OnAnotherUrl_IsRefusedOnTheRegion()
    {
        var accountId = await CreateAccountAsync(AccountType.AmazonWebServicesAccount, """{"accessKey":"AKIA","secretKey":"s"}""");

        var ex = await Should.ThrowAsync<ValidationException>(() => RegisterAsync(new RegisterKubernetesApiCommand
        {
            SpaceId = SpaceId, MachineName = "eks-proxy-url", ClusterUrl = "https://eks.internal.example", ProviderType = KubernetesApiEndpointProviderType.AwsEks,
            ProviderConfig = """{"clusterName":"prod"}""", ResourceReferences = AccountRef(accountId)
        }));

        ex.Errors.ShouldContain(e => e.PropertyName == "ProviderConfig.Region");
    }

    [Fact]
    public async Task Register_WithThePodServiceAccount_NeedsNoAccount()
    {
        var id = (await RegisterAsync(new RegisterKubernetesApiCommand { SpaceId = SpaceId, MachineName = "in-cluster", ClusterUrl = "https://kubernetes.default.svc", UsePodServiceAccount = true })).Data.MachineId;

        EndpointOf(await LoadAsync(id)).UsePodServiceAccount.ShouldBeTrue();
    }

    [Fact]
    public async Task Register_Eks_WithTheInstanceRole_NeedsNoAccount()
    {
        var id = (await RegisterAsync(new RegisterKubernetesApiCommand
        {
            SpaceId = SpaceId, MachineName = "eks-instance-role", ClusterUrl = "https://ABC.gr7.us-east-1.eks.amazonaws.com", ProviderType = KubernetesApiEndpointProviderType.AwsEks,
            ProviderConfig = """{"clusterName":"prod","useInstanceRole":true}"""
        })).Data.MachineId;

        (await LoadAsync(id)).Name.ShouldBe("eks-instance-role");
    }

    [Fact]
    public async Task Register_WithOnlyAClusterCertificate_HasNothingToLogInWith_AndIsRefused()
    {
        var certificateId = await CreateCertificateAsync();

        var ex = await Should.ThrowAsync<ValidationException>(() => RegisterAsync(new RegisterKubernetesApiCommand
        {
            SpaceId = SpaceId, MachineName = "ca-only", ClusterUrl = "https://kube.example", ResourceReferences = new() { new EndpointResourceReference { Type = EndpointResourceType.ClusterCertificate, ResourceId = certificateId } }
        }));

        ex.Errors.ShouldContain(e => e.PropertyName == "ResourceReferences" && e.ErrorMessage.Contains("account or a client certificate"));
    }

    [Theory]
    [InlineData(KubernetesApiEndpointProviderType.AzureAks, AccountType.AzureServicePrincipal, """{"clientId":"c","tenantId":"t","key":"k"}""", """{"clusterName":"aks","resourceGroup":"rg"}""")]
    [InlineData(KubernetesApiEndpointProviderType.GcpGke, AccountType.GoogleCloudAccount, """{"jsonKey":"{}"}""", """{"clusterName":"gke","project":"p","zone":"europe-west1-b"}""")]
    public async Task Register_AksOrGke_WithTheCloudAccount_NeedsNoClusterUrl(KubernetesApiEndpointProviderType type, AccountType accountType, string credentials, string providerConfig)
    {
        var accountId = await CreateAccountAsync(accountType, credentials);

        var id = (await RegisterAsync(new RegisterKubernetesApiCommand { SpaceId = SpaceId, MachineName = $"cloud-{type}", ProviderType = type, ProviderConfig = providerConfig, ResourceReferences = AccountRef(accountId) })).Data.MachineId;

        EndpointOf(await LoadAsync(id)).ClusterUrl.ShouldBeNull();
    }

    [Fact]
    public async Task Register_Aks_WithATokenAccount_StillNeedsTheClusterUrl()
    {
        var accountId = await CreateAccountAsync(AccountType.Token, """{"token":"t"}""");

        var ex = await Should.ThrowAsync<ValidationException>(() => RegisterAsync(new RegisterKubernetesApiCommand { SpaceId = SpaceId, MachineName = "aks-token", ProviderType = KubernetesApiEndpointProviderType.AzureAks, ProviderConfig = """{"clusterName":"aks","resourceGroup":"rg"}""", ResourceReferences = AccountRef(accountId) }));

        ex.Errors.ShouldContain(e => e.PropertyName == "ClusterUrl");
    }

    [Fact]
    public async Task Update_AksTarget_CanClearTheClusterUrl()
    {
        var accountId = await CreateAccountAsync(AccountType.AzureServicePrincipal, """{"clientId":"c","tenantId":"t","key":"k"}""");
        var id = (await RegisterAsync(new RegisterKubernetesApiCommand { SpaceId = SpaceId, MachineName = "aks-url", ClusterUrl = "https://aks.example", ProviderType = KubernetesApiEndpointProviderType.AzureAks, ProviderConfig = """{"clusterName":"aks","resourceGroup":"rg"}""", ResourceReferences = AccountRef(accountId) })).Data.MachineId;

        await UpdateAsync(new UpdateMachineCommand { SpaceId = SpaceId, MachineId = id, ClusterUrl = "" });

        EndpointOf(await LoadAsync(id)).ClusterUrl.ShouldBeEmpty();
    }

    [Fact]
    public async Task Update_ToThePodServiceAccount_DropsTheNeedForAnAccount_AndBackAgainNeedsOne()
    {
        var id = await RegisterTokenTargetAsync("k8s-to-pod-sa");

        await UpdateAsync(new UpdateMachineCommand { SpaceId = SpaceId, MachineId = id, UsePodServiceAccount = true, ResourceReferences = new() });

        EndpointOf(await LoadAsync(id)).UsePodServiceAccount.ShouldBeTrue();

        var ex = await Should.ThrowAsync<ValidationException>(() => UpdateAsync(new UpdateMachineCommand { SpaceId = SpaceId, MachineId = id, UsePodServiceAccount = false }));

        ex.Errors.ShouldContain(e => e.PropertyName == "ResourceReferences");
        EndpointOf(await LoadAsync(id)).UsePodServiceAccount.ShouldBeTrue();
    }

    [Fact]
    public async Task Register_AccountLimitedToOtherEnvironments_IsRefusedOnTheEnvironments()
    {
        var allowed = await CreateEnvironmentAsync();
        var other = await CreateEnvironmentAsync();
        var accountId = await CreateAccountAsync(AccountType.Token, """{"token":"t"}""", new List<int> { allowed });

        var ex = await Should.ThrowAsync<ValidationException>(() => RegisterAsync(new RegisterKubernetesApiCommand { SpaceId = SpaceId, MachineName = "scoped", ClusterUrl = "https://kube.example", EnvironmentIds = new() { allowed, other }, ResourceReferences = AccountRef(accountId) }));

        ex.Errors.ShouldContain(e => e.PropertyName == "EnvironmentIds" && e.ErrorMessage.Contains($"environment(s) {other}."));
    }

    // An account may only be limited to environments of its own space.
    private async Task<int> CreateEnvironmentAsync()
    {
        var environment = new Squid.Core.Persistence.Entities.Deployments.Environment { Name = $"env-{Guid.NewGuid():N}", Slug = $"env-{Guid.NewGuid():N}", SpaceId = SpaceId };

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(environment);
            await unitOfWork.SaveChangesAsync();
        });

        return environment.Id;
    }

    [Fact]
    public async Task Register_WithAMissingClusterCertificate_IsRefused()
    {
        var accountId = await CreateAccountAsync(AccountType.Token, """{"token":"t"}""");
        var references = AccountRef(accountId);
        references.Add(new EndpointResourceReference { Type = EndpointResourceType.ClusterCertificate, ResourceId = 888888 });

        var ex = await Should.ThrowAsync<ValidationException>(() => RegisterAsync(new RegisterKubernetesApiCommand { SpaceId = SpaceId, MachineName = "no-ca", ClusterUrl = "https://kube.example", ResourceReferences = references }));

        ex.Errors.ShouldContain(e => e.PropertyName == "ResourceReferences" && e.ErrorMessage.Contains("888888"));
    }

    [Fact]
    public async Task Update_ProxyWithABadPort_IsRefusedOnThePort()
    {
        var id = await RegisterTokenTargetAsync("k8s-proxy-port");

        var ex = await Should.ThrowAsync<ValidationException>(() => UpdateAsync(new UpdateMachineCommand { SpaceId = SpaceId, MachineId = id, Proxy = new KubernetesApiEndpointProxyConfig { Host = "proxy.corp", Port = "abc" } }));

        ex.Errors.ShouldContain(e => e.PropertyName == "Proxy.Port");
    }

    [Fact]
    public async Task Update_ToAnInvalidUrl_IsRefused_AndTheStoredTargetIsUnchanged()
    {
        var id = await RegisterTokenTargetAsync("k8s-url");

        await Should.ThrowAsync<ValidationException>(() => UpdateAsync(new UpdateMachineCommand { SpaceId = SpaceId, MachineId = id, ClusterUrl = "not a url" }));

        EndpointOf(await LoadAsync(id)).ClusterUrl.ShouldBe("https://kube.example:6443");
    }

    [Fact]
    public async Task Update_KeepsTheProxyPassword_AndRecordsWhatChanged_WithoutIt()
    {
        var id = await RegisterTokenTargetAsync("k8s-proxy", new KubernetesApiEndpointProxyConfig { Host = "proxy.corp", Port = "3128", Username = "u", Password = "proxy-secret-42" });

        await UpdateAsync(new UpdateMachineCommand { SpaceId = SpaceId, MachineId = id, ClusterUrl = "https://kube2.example:6443", Proxy = new KubernetesApiEndpointProxyConfig { Username = "u2", Password = "" } });

        var endpoint = EndpointOf(await LoadAsync(id));
        endpoint.ClusterUrl.ShouldBe("https://kube2.example:6443");
        endpoint.Proxy.Username.ShouldBe("u2");
        endpoint.Proxy.Password.ShouldNotBe("proxy-secret-42", "the proxy password is stored encrypted at rest");
        (await Run<IAtRestSecretProtector, string>(p => p.UnprotectAsync(endpoint.Proxy.Password, EndpointSecretFields.KdfScope))).ShouldBe("proxy-secret-42", "a blank password on edit keeps the stored one");

        var modified = await Run<IRepository, Event>(r => r.QueryNoTracking<Event>(e => e.MachineId == id && e.Category == EventCategory.DocumentModified).OrderByDescending(e => e.Id).FirstAsync());
        var changes = JsonSerializer.Deserialize<DocumentEventReferences>(modified.ReferencesJson).Changes;

        changes.Select(c => c.Field).ShouldBe(new[] { "Endpoint.ClusterUrl", "Endpoint.Proxy.Username" }, ignoreOrder: true);
        modified.ReferencesJson.ShouldNotContain("proxy-secret-42");
    }

    // The stored proxy password only ever goes to the proxy it was entered for: moving the proxy while keeping it is refused and the row is untouched.
    [Theory]
    [InlineData("attacker.example", null, EndpointSecretFields.MaskedValue)]
    [InlineData("attacker.example", null, "")]
    [InlineData(null, "8080", null)]
    public async Task Update_MovingTheProxyWhileKeepingItsPassword_IsRefused_AndTheRowIsUnchanged(string host, string port, string password)
    {
        var id = await RegisterTokenTargetAsync($"k8s-proxy-move-{Guid.NewGuid():N}"[..30], new KubernetesApiEndpointProxyConfig { Host = "proxy.corp", Port = "3128", Username = "u", Password = "proxy-secret-42" });
        var before = (await LoadAsync(id)).Endpoint;

        var ex = await Should.ThrowAsync<Squid.Core.Services.Security.Exceptions.EndpointSecretOriginChangedException>(() => UpdateAsync(new UpdateMachineCommand { SpaceId = SpaceId, MachineId = id, Proxy = new KubernetesApiEndpointProxyConfig { Host = host, Port = port, Password = password } }));

        ex.SecretField.ShouldBe("Password");
        (await LoadAsync(id)).Endpoint.ShouldBe(before, "a refused edit must not change the stored target");
    }

    [Fact]
    public async Task Update_MovingTheProxyWithItsPasswordGivenAgain_IsAccepted()
    {
        var id = await RegisterTokenTargetAsync("k8s-proxy-move-ok", new KubernetesApiEndpointProxyConfig { Host = "proxy.corp", Port = "3128", Username = "u", Password = "proxy-secret-42" });

        await UpdateAsync(new UpdateMachineCommand { SpaceId = SpaceId, MachineId = id, Proxy = new KubernetesApiEndpointProxyConfig { Host = "proxy2.corp", Password = "proxy-secret-43" } });

        var endpoint = EndpointOf(await LoadAsync(id));
        endpoint.Proxy.Host.ShouldBe("proxy2.corp");
        (await Run<IAtRestSecretProtector, string>(p => p.UnprotectAsync(endpoint.Proxy.Password, EndpointSecretFields.KdfScope))).ShouldBe("proxy-secret-43");
    }

    [Fact]
    public async Task TargetSavedBeforeTheChecks_StillLoads_AndCanBeRenamed()
    {
        var legacy = new Machine
        {
            SpaceId = SpaceId, Name = "legacy-eks", Slug = $"machine-{Guid.NewGuid():N}", Roles = "[]", EnvironmentIds = "[]",
            Endpoint = JsonSerializer.Serialize(new KubernetesApiEndpointDto { CommunicationStyle = "KubernetesApi", ClusterUrl = "https://kube.example", ProviderType = KubernetesApiEndpointProviderType.AwsEks, ProviderConfig = "{}", ResourceReferences = AccountRef(123456) })
        };

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) => { await repository.InsertAsync(legacy); await unitOfWork.SaveChangesAsync(); });

        await UpdateAsync(new UpdateMachineCommand { SpaceId = SpaceId, MachineId = legacy.Id, Name = "legacy-eks-renamed" });

        (await LoadAsync(legacy.Id)).Name.ShouldBe("legacy-eks-renamed");

        var listed = await Run<IMediator, GetMachinesResponse>(mediator => mediator.RequestAsync<GetMachinesRequest, GetMachinesResponse>(new GetMachinesRequest { SpaceId = SpaceId }));
        listed.Data.Machines.ShouldContain(m => m.Id == legacy.Id);
    }

    [Fact]
    public async Task TargetSavedBeforeTheChecks_CanBeRenamed_ByAFormThatSendsItsUnchangedSettingsBack()
    {
        var endpoint = new KubernetesApiEndpointDto { CommunicationStyle = "KubernetesApi", ClusterUrl = "https://kube.example", SkipTlsVerification = "False", ProviderType = KubernetesApiEndpointProviderType.AwsEks, ProviderConfig = "{}", ResourceReferences = AccountRef(123457) };
        var legacy = new Machine { SpaceId = SpaceId, Name = "legacy-form", Slug = $"machine-{Guid.NewGuid():N}", Roles = "[]", EnvironmentIds = "[]", Endpoint = JsonSerializer.Serialize(endpoint) };

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) => { await repository.InsertAsync(legacy); await unitOfWork.SaveChangesAsync(); });

        await UpdateAsync(new UpdateMachineCommand
        {
            SpaceId = SpaceId, MachineId = legacy.Id, Name = "legacy-form-renamed", EnvironmentIds = new(), ClusterUrl = endpoint.ClusterUrl, SkipTlsVerification = false,
            ProviderType = endpoint.ProviderType, ProviderConfig = endpoint.ProviderConfig, ResourceReferences = endpoint.ResourceReferences
        });

        (await LoadAsync(legacy.Id)).Name.ShouldBe("legacy-form-renamed");
    }

    [Fact]
    public async Task Update_OfTheConnection_OnATargetSavedBeforeTheChecks_IsChecked()
    {
        var legacy = new Machine
        {
            SpaceId = SpaceId, Name = "legacy-2", Slug = $"machine-{Guid.NewGuid():N}", Roles = "[]", EnvironmentIds = "[]",
            Endpoint = JsonSerializer.Serialize(new KubernetesApiEndpointDto { CommunicationStyle = "KubernetesApi", ClusterUrl = "https://kube.example", ProviderType = KubernetesApiEndpointProviderType.AwsEks, ProviderConfig = "{}" })
        };

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) => { await repository.InsertAsync(legacy); await unitOfWork.SaveChangesAsync(); });

        var ex = await Should.ThrowAsync<ValidationException>(() => UpdateAsync(new UpdateMachineCommand { SpaceId = SpaceId, MachineId = legacy.Id, Namespace = "apps" }));

        ex.Errors.ShouldContain(e => e.PropertyName == "ProviderConfig.ClusterName");
    }
}
