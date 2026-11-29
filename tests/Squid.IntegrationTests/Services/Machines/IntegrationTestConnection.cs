using System.Security.Cryptography;
using System.Text.Json;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Caching.Redis;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.Deployments.Account;
using Squid.Message.Commands.Deployments.Account;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Deployments.Machine;
using Squid.Message.Enums.Caching;
using StackExchange.Redis;

namespace Squid.IntegrationTests.Services.Machines;

/// <summary>
/// Real Postgres and the real container, through the mediator: every "Test connection" command reaches its tester, a
/// draft target runs the real KubernetesApi health check (kubectl against a port nothing listens on) and records nothing,
/// a saved target records its result like the manual health check, and accounts are tested or explained.
/// </summary>
public class IntegrationTestConnection : TestBase
{
    private const int SpaceId = 890;
    private const string Unreachable = "https://127.0.0.1:1";

    public IntegrationTestConnection() : base("TestConnection", "squid_it_test_connection")
    {
    }

    private Task<int> CreateAccountAsync(AccountType type, object credentials) => Run<IDeploymentAccountService, int>(async service => (await service.CreateAsync(new CreateDeploymentAccountCommand
    {
        SpaceId = SpaceId, Name = $"acc-{Guid.NewGuid():N}", AccountType = type, Credentials = JsonSerializer.SerializeToElement(credentials)
    }, CancellationToken.None)).DeploymentAccount.Id);

    private static List<EndpointResourceReference> AccountRef(int id) => new() { new EndpointResourceReference { Type = EndpointResourceType.AuthenticationAccount, ResourceId = id } };

    // The health-check coordinator takes its per-machine lock in Redis, as in production.
    private static readonly Lazy<ConnectionMultiplexer> Redis = new(() => ConnectionMultiplexer.Connect(System.Environment.GetEnvironmentVariable("SQUID_TEST_REDIS_CONN_STRING") ?? "127.0.0.1:6379,password=,ssl=False,abortConnect=False,syncTimeout=5000"));

    private static void WithRedis(ContainerBuilder builder)
    {
        builder.RegisterInstance(Redis.Value).Keyed<ConnectionMultiplexer>(RedisServer.System).ExternallyOwned();
        builder.RegisterInstance(Redis.Value).Keyed<ConnectionMultiplexer>(RedisServer.Vector).ExternallyOwned();
    }

    private Task<TR> Send<TC, TR>(TC command) where TC : class, Mediator.Net.Contracts.ICommand where TR : class, Mediator.Net.Contracts.IResponse => Run<IMediator, TR>(mediator => mediator.SendAsync<TC, TR>(command), WithRedis);

    private Task<int> MachineCountAsync() => Run<IRepository, int>(repository => repository.QueryNoTracking<Machine>(m => m.SpaceId == SpaceId).CountAsync());

    [Fact]
    public async Task DraftTarget_RunsTheRealHealthCheck_ExplainsTheFailure_AndSavesNothing()
    {
        var accountId = await CreateAccountAsync(AccountType.Token, new TokenCredentials { Token = "t" });

        var response = await Send<TestKubernetesApiConnectionCommand, TestConnectionResponse>(new TestKubernetesApiConnectionCommand { SpaceId = SpaceId, ClusterUrl = Unreachable, SkipTlsVerification = true, ResourceReferences = AccountRef(accountId) }).WaitAsync(TimeSpan.FromMinutes(3));

        response.Data.Successful.ShouldBeFalse();
        response.Data.Cause.ShouldBe(KubernetesConnectionFailureClassifier.ConnectionRefused, $"the shared classifier explains kubectl's refusal; output: {response.Data.Output}");
        response.Data.Output.ShouldContain("was refused");
        (await MachineCountAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task DraftTarget_WithInvalidSettings_IsRefusedBeforeAnythingRuns()
    {
        var ex = await Should.ThrowAsync<ValidationException>(() => Send<TestKubernetesApiConnectionCommand, TestConnectionResponse>(new TestKubernetesApiConnectionCommand { SpaceId = SpaceId, ClusterUrl = "not a url", ResourceReferences = AccountRef(424242) }));

        ex.Errors.Select(e => e.PropertyName).ShouldContain("ClusterUrl");
        ex.Errors.Select(e => e.PropertyName).ShouldContain("ResourceReferences");
    }

    [Fact]
    public async Task SavedTarget_RecordsTheResult_LikeTheManualHealthCheck()
    {
        var accountId = await CreateAccountAsync(AccountType.Token, new TokenCredentials { Token = "t" });
        var machineId = (await Send<RegisterKubernetesApiCommand, RegisterMachineResponse>(new RegisterKubernetesApiCommand { SpaceId = SpaceId, MachineName = "unreachable", ClusterUrl = Unreachable, SkipTlsVerification = true, ResourceReferences = AccountRef(accountId) })).Data.MachineId;

        var response = await Send<TestMachineConnectionCommand, TestConnectionResponse>(new TestMachineConnectionCommand { SpaceId = SpaceId, MachineId = machineId }).WaitAsync(TimeSpan.FromMinutes(3));

        response.Data.Successful.ShouldBeFalse();
        response.Data.Cause.ShouldBe(KubernetesConnectionFailureClassifier.ConnectionRefused, response.Data.Output);

        var machine = await Run<IRepository, Machine>(repository => repository.QueryNoTracking<Machine>(m => m.Id == machineId).SingleAsync());
        machine.HealthStatus.ShouldBe(MachineHealthStatus.Unavailable);
        machine.HealthLastChecked.ShouldNotBeNull();

        var targets = await Send<TestDeploymentAccountTargetsCommand, TestDeploymentAccountTargetsResponse>(new TestDeploymentAccountTargetsCommand { SpaceId = SpaceId, AccountId = accountId }).WaitAsync(TimeSpan.FromMinutes(3));
        targets.Data.ShouldHaveSingleItem().MachineId.ShouldBe(machineId);
    }

    // Saved before registration was checked, so the reference points at nothing (the delete guard keeps new ones from doing so).
    private async Task<int> InsertLegacyTargetAsync(string name, List<EndpointResourceReference> references)
    {
        var machine = new Machine
        {
            SpaceId = SpaceId, Name = name, Slug = $"machine-{Guid.NewGuid():N}", Roles = "[]", EnvironmentIds = "[]",
            Endpoint = JsonSerializer.Serialize(new KubernetesApiEndpointDto { CommunicationStyle = "KubernetesApi", ClusterUrl = Unreachable, SkipTlsVerification = "True", ResourceReferences = references })
        };

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) => { await repository.InsertAsync(machine); await unitOfWork.SaveChangesAsync(); });

        return machine.Id;
    }

    [Fact]
    public async Task SavedTarget_WhoseAccountIsGone_SaysSoVerbatim()
    {
        var machineId = await InsertLegacyTargetAsync("account-gone", AccountRef(515151));

        var response = await Send<TestMachineConnectionCommand, TestConnectionResponse>(new TestMachineConnectionCommand { SpaceId = SpaceId, MachineId = machineId }).WaitAsync(TimeSpan.FromMinutes(3));

        response.Data.Successful.ShouldBeFalse();
        response.Data.Cause.ShouldBe(new EndpointAccountNotFoundException("account-gone", 515151).Message);
    }

    [Fact]
    public async Task SavedTarget_WhoseClusterCertificateIsGone_SaysSoVerbatim()
    {
        var accountId = await CreateAccountAsync(AccountType.Token, new TokenCredentials { Token = "t" });
        var references = AccountRef(accountId);
        references.Add(new EndpointResourceReference { Type = EndpointResourceType.ClusterCertificate, ResourceId = 626262 });
        var machineId = await InsertLegacyTargetAsync("ca-gone", references);

        var response = await Send<TestMachineConnectionCommand, TestConnectionResponse>(new TestMachineConnectionCommand { SpaceId = SpaceId, MachineId = machineId }).WaitAsync(TimeSpan.FromMinutes(3));

        response.Data.Cause.ShouldBe(new EndpointCertificateNotFoundException("ca-gone", 626262, EndpointResourceType.ClusterCertificate).Message);
    }

    [Fact]
    public async Task SavedTarget_WithNothingToLogInWith_SaysSoVerbatim()
    {
        var machineId = await InsertLegacyTargetAsync("no-auth", new List<EndpointResourceReference>());

        var response = await Send<TestMachineConnectionCommand, TestConnectionResponse>(new TestMachineConnectionCommand { SpaceId = SpaceId, MachineId = machineId }).WaitAsync(TimeSpan.FromMinutes(3));

        response.Data.Cause.ShouldBe(new KubernetesAuthenticationNotConfiguredException("no-auth").Message);
    }

    // The edit form sends no proxy, so the stored one (nothing listens there) is what kubectl goes through: the unresolvable
    // cluster host is never looked up and the refusal comes from the proxy. Without the stored proxy the draft would fail
    // on DNS (or on whatever proxy the host itself has), never with a refusal.
    [Fact]
    public async Task DraftOfAnEditedTarget_RunsWithTheStoredProxy_AndRecordsNothing()
    {
        var accountId = await CreateAccountAsync(AccountType.Token, new TokenCredentials { Token = "t" });
        var proxy = new KubernetesApiEndpointProxyConfig { Host = "127.0.0.1", Port = "1", Username = "u", Password = "stored-proxy-secret" };
        var machineId = (await Send<RegisterKubernetesApiCommand, RegisterMachineResponse>(new RegisterKubernetesApiCommand { SpaceId = SpaceId, MachineName = "behind-proxy", ClusterUrl = "https://kube.invalid:6443", SkipTlsVerification = true, Proxy = proxy, ResourceReferences = AccountRef(accountId) })).Data.MachineId;
        var before = await Run<IRepository, Machine>(repository => repository.QueryNoTracking<Machine>(m => m.Id == machineId).SingleAsync());
        var draft = new TestKubernetesApiConnectionCommand { SpaceId = SpaceId, MachineId = machineId, ClusterUrl = "https://kube2.invalid:6443", SkipTlsVerification = true };

        var edited = await Send<TestKubernetesApiConnectionCommand, TestConnectionResponse>(draft).WaitAsync(TimeSpan.FromMinutes(3));

        edited.Data.Cause.ShouldBe(KubernetesConnectionFailureClassifier.ConnectionRefused, $"kubectl must have gone through the stored proxy; output: {edited.Data.Output}");
        edited.Data.Output.ShouldContain("kube2.invalid", Case.Sensitive, "the draft's Cluster URL replaces the stored one");
        edited.Data.Output.ShouldNotContain("stored-proxy-secret");

        var after = await Run<IRepository, Machine>(repository => repository.QueryNoTracking<Machine>(m => m.Id == machineId).SingleAsync());
        after.Endpoint.ShouldBe(before.Endpoint);
        after.HealthLastChecked.ShouldBe(before.HealthLastChecked);
    }

    [Fact]
    public async Task SavedTarget_InAnotherSpace_IsNotFound()
    {
        var accountId = await CreateAccountAsync(AccountType.Token, new TokenCredentials { Token = "t" });
        var machineId = (await Send<RegisterKubernetesApiCommand, RegisterMachineResponse>(new RegisterKubernetesApiCommand { SpaceId = SpaceId, MachineName = "elsewhere", ClusterUrl = Unreachable, ResourceReferences = AccountRef(accountId) })).Data.MachineId;

        await Should.ThrowAsync<Squid.Core.Services.Machines.Exceptions.MachineNotFoundException>(() => Send<TestMachineConnectionCommand, TestConnectionResponse>(new TestMachineConnectionCommand { SpaceId = SpaceId + 1, MachineId = machineId }));
    }

    [Fact]
    public async Task DraftAccount_IsTestedByItsTester()
    {
        using var rsa = RSA.Create(2048);

        var response = await Send<TestDeploymentAccountCommand, TestDeploymentAccountResponse>(new TestDeploymentAccountCommand { SpaceId = SpaceId, AccountType = AccountType.SshKeyPair, Credentials = JsonSerializer.SerializeToElement(new SshKeyPairCredentials { Username = "deploy", PrivateKeyFile = rsa.ExportRSAPrivateKeyPem() }) });

        response.Data.Successful.ShouldBeTrue(response.Data.Cause);
    }

    [Fact]
    public async Task SavedTokenAccount_SaysOnlyItsTargetsCanProveIt()
    {
        var accountId = await CreateAccountAsync(AccountType.Token, new TokenCredentials { Token = "t" });

        var response = await Send<TestSavedDeploymentAccountCommand, TestDeploymentAccountResponse>(new TestSavedDeploymentAccountCommand { SpaceId = SpaceId, AccountId = accountId });

        response.Data.Verifiable.ShouldBeFalse();
        response.Data.Cause.ShouldContain("Test the targets that use this account");
    }
}
