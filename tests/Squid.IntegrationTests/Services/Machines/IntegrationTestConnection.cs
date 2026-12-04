using System.Security.Cryptography;
using System.Text.Json;
using System.Net.Http;
using FluentValidation;
using Moq;
using Squid.Core.Services.Http;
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
[Collection(Squid.IntegrationTests.Helpers.SharedRedisCollection.Name)]
public class IntegrationTestConnection : IntegrationTestBase<IntegrationTestConnection>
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
        var draft = new TestMachineConnectionDraftCommand { SpaceId = SpaceId, MachineId = machineId, ClusterUrl = "https://kube2.invalid:6443", SkipTlsVerification = true };

        var edited = await Send<TestMachineConnectionDraftCommand, TestConnectionResponse>(draft).WaitAsync(TimeSpan.FromMinutes(3));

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

    // The AWS account tester signs with the SigV4 signer shared with squid-calamari (Squid.CloudAuth); through the real
    // container and mediator, only the HTTP transport is replaced, so the request STS would receive is what is asserted.
    [Theory]
    [InlineData(200, null, true)]
    [InlineData(403, "SignatureDoesNotMatch", false)]
    public async Task DraftAwsAccount_IsProvedWithASignedStsCall_ThroughTheSharedSigner(int status, string errorCode, bool expectSuccess)
    {
        var sts = new RecordingHandler(status, errorCode == null
            ? """<GetCallerIdentityResponse xmlns="https://sts.amazonaws.com/doc/2011-06-15/"><GetCallerIdentityResult><Arn>arn:aws:iam::111122223333:user/ci</Arn></GetCallerIdentityResult></GetCallerIdentityResponse>"""
            : $"""<ErrorResponse><Error><Code>{errorCode}</Code><Message>The request signature we calculated does not match.</Message></Error></ErrorResponse>""");
        var http = new Mock<ISquidHttpClientFactory>();
        http.Setup(f => f.CreateClient(It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<Dictionary<string, string>>())).Returns(() => new HttpClient(sts, disposeHandler: false));

        var response = await Run<IMediator, TestDeploymentAccountResponse>(mediator => mediator.SendAsync<TestDeploymentAccountCommand, TestDeploymentAccountResponse>(new TestDeploymentAccountCommand { SpaceId = SpaceId, AccountType = AccountType.AmazonWebServicesAccount, Credentials = JsonSerializer.SerializeToElement(new AwsCredentials { AccessKey = "AKIAINTEGRATION1", SecretKey = "integration-secret" }) }), builder => { WithRedis(builder); builder.RegisterInstance(http.Object).As<ISquidHttpClientFactory>(); });

        response.Data.Successful.ShouldBe(expectSuccess, response.Data.Cause);
        sts.Uri.ShouldBe("https://sts.amazonaws.com/");
        sts.Body.ShouldBe("Action=GetCallerIdentity&Version=2011-06-15");
        sts.Authorization.ShouldStartWith("AWS4-HMAC-SHA256 Credential=AKIAINTEGRATION1/");
        sts.Authorization.ShouldContain("/us-east-1/sts/aws4_request, SignedHeaders=content-type;host;x-amz-date, Signature=");
        (response.Data.Cause + response.Data.Output).ShouldNotContain("integration-secret");

        if (!expectSuccess) response.Data.Cause.ShouldBe("AWS rejected the secret key of this account: SignatureDoesNotMatch, so the Secret Access Key does not belong to its access key ID. Enter the secret key issued with that access key, or create a new key pair (access key ****ION1, a long-term key (AKIA); region us-east-1; STS https://sts.amazonaws.com/).");
    }

    // The builder the container hands out finds no squid-calamari on this host (it is in the API image only), so an EKS
    // target keeps the AWS CLI exactly as before; the native path is chosen only where the binary ships.
    [Fact]
    public async Task ContainerBuiltContextScript_WithoutBundledSquidCalamari_KeepsTheAwsCli()
    {
        if (File.Exists(KubernetesApiCredentialPlugin.BundledPath)) return;

        var endpoint = new KubernetesApiEndpointDto { ClusterUrl = "https://k8s.example.com", ProviderType = KubernetesApiEndpointProviderType.AwsEks, ProviderConfig = JsonSerializer.Serialize(new KubernetesApiAwsEksConfig { ClusterName = "prod", Region = "us-east-1" }) };
        var context = new Squid.Core.Services.DeploymentExecution.Transport.EndpointContext { TargetName = "eks", EndpointJson = JsonSerializer.Serialize(endpoint) };
        context.SetAccountData(AccountType.AmazonWebServicesAccount, JsonSerializer.Serialize(new AwsCredentials { AccessKey = "AKIA", SecretKey = "s" }), "account");

        var script = await Run<IKubernetesApiContextScriptBuilder, string>(builder => Task.FromResult(builder.WrapWithContext("true", new Squid.Core.Services.DeploymentExecution.Transport.ScriptContext { Endpoint = context, Syntax = Squid.Message.Models.Deployments.Execution.ScriptSyntax.Bash })));

        script.ShouldContain("KUBE_CREDENTIAL_PLUGIN=\"$(b64d '')\"");
        script.ShouldContain("--exec-command=aws");
    }

    // The Azure account tester signs in through the token client shared with squid-calamari's AKS plugin (Squid.CloudAuth);
    // through the real container and mediator only the HTTP transport is replaced, so the request Entra ID would receive
    // is asserted byte for byte (unchanged from before the shared client).
    [Theory]
    [InlineData(200, null, true)]
    [InlineData(401, "AADSTS7000215", false)]
    public async Task DraftAzureAccount_IsProvedWithAClientCredentialsSignIn_ThroughTheSharedClient(int status, string errorCode, bool expectSuccess)
    {
        var entra = new RecordingHandler(status, errorCode == null ? """{"token_type":"Bearer","expires_in":3599,"access_token":"never-shown"}""" : $$"""{"error":"invalid_client","error_description":"{{errorCode}}: Invalid client secret provided."}""");
        var http = new Mock<ISquidHttpClientFactory>();
        http.Setup(f => f.CreateClient(It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<Dictionary<string, string>>())).Returns(() => new HttpClient(entra, disposeHandler: false));

        var response = await Run<IMediator, TestDeploymentAccountResponse>(mediator => mediator.SendAsync<TestDeploymentAccountCommand, TestDeploymentAccountResponse>(new TestDeploymentAccountCommand { SpaceId = SpaceId, AccountType = AccountType.AzureServicePrincipal, Credentials = JsonSerializer.SerializeToElement(new AzureServicePrincipalCredentials { TenantId = "tenant-1", ClientId = "client-1", Key = "integration-secret", SubscriptionNumber = "sub" }) }), builder => { WithRedis(builder); builder.RegisterInstance(http.Object).As<ISquidHttpClientFactory>(); });

        response.Data.Successful.ShouldBe(expectSuccess, response.Data.Cause);
        entra.Uri.ShouldBe("https://login.microsoftonline.com/tenant-1/oauth2/v2.0/token");
        entra.Body.ShouldBe("client_secret=integration-secret&client_id=client-1&scope=https%3A%2F%2Fmanagement.azure.com%2F.default&grant_type=client_credentials");
        (response.Data.Cause + response.Data.Output).ShouldNotContain("integration-secret");
        (response.Data.Cause + response.Data.Output).ShouldNotContain("never-shown");

        if (!expectSuccess) response.Data.Cause.ShouldBe("Azure rejected the client secret: AADSTS7000215 — the secret is wrong. Use the secret's value, not its id.");
    }

    // The builder the container hands out finds no squid-calamari on this host (it is in the API image only), so an AKS
    // target keeps the Azure CLI exactly as before; the native path is chosen only where the binary ships.
    [Theory]
    [InlineData(AccountType.AzureServicePrincipal)]
    [InlineData(AccountType.AzureOidc)]
    public async Task ContainerBuiltContextScript_WithoutBundledSquidCalamari_KeepsTheAzureCli(AccountType accountType)
    {
        if (File.Exists(KubernetesApiCredentialPlugin.BundledPath)) return;

        var endpoint = new KubernetesApiEndpointDto { ClusterUrl = "", ProviderType = KubernetesApiEndpointProviderType.AzureAks, ProviderConfig = JsonSerializer.Serialize(new KubernetesApiAzureAksConfig { ClusterName = "aks", ResourceGroup = "rg" }) };
        var context = new Squid.Core.Services.DeploymentExecution.Transport.EndpointContext { TargetName = "aks", EndpointJson = JsonSerializer.Serialize(endpoint) };
        object credentials = accountType == AccountType.AzureOidc ? new AzureOidcCredentials { ClientId = "c", TenantId = "t", SubscriptionNumber = "s", Jwt = "j" } : new AzureServicePrincipalCredentials { ClientId = "c", TenantId = "t", SubscriptionNumber = "s", Key = "k" };
        context.SetAccountData(accountType, JsonSerializer.Serialize(credentials), "account");

        var script = await Run<IKubernetesApiContextScriptBuilder, string>(builder => Task.FromResult(builder.WrapWithContext("true", new Squid.Core.Services.DeploymentExecution.Transport.ScriptContext { Endpoint = context, Syntax = Squid.Message.Models.Deployments.Execution.ScriptSyntax.Bash })));

        script.ShouldContain("KUBE_CREDENTIAL_PLUGIN=\"$(b64d '')\"");
        script.ShouldContain("az aks get-credentials");
        script.ShouldContain("--authority-host=$(b64d 'aHR0cHM6Ly9sb2dpbi5taWNyb3NvZnRvbmxpbmUuY29tLw==')", Case.Sensitive, "the global cloud's authority host, as the server has no AZURE_CLOUD_NAME");
    }

    // The Google Cloud account tester signs its assertion with the signer shared with squid-calamari's GKE plugin
    // (Squid.CloudAuth); through the real container and mediator only the HTTP transport is replaced, so the request Google
    // would receive is asserted field by field and the signature verified with the key (unchanged from before the move).
    [Theory]
    [InlineData(200, null, true)]
    [InlineData(400, "Invalid JWT Signature.", false)]
    public async Task DraftGoogleAccount_IsProvedWithAJwtBearerSignIn_ThroughTheSharedSigner(int status, string errorDescription, bool expectSuccess)
    {
        using var rsa = RSA.Create(2048);
        var key = JsonSerializer.Serialize(new Dictionary<string, string> { ["type"] = "service_account", ["client_email"] = "it@proj.iam.gserviceaccount.com", ["private_key"] = rsa.ExportPkcs8PrivateKeyPem(), ["token_uri"] = "https://oauth2.googleapis.com/token" });
        var google = new RecordingHandler(status, errorDescription == null ? """{"access_token":"never-shown","expires_in":3599}""" : $$"""{"error":"invalid_grant","error_description":"{{errorDescription}}"}""");
        var http = new Mock<ISquidHttpClientFactory>();
        http.Setup(f => f.CreateClient(It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<Dictionary<string, string>>())).Returns(() => new HttpClient(google, disposeHandler: false));

        var response = await Run<IMediator, TestDeploymentAccountResponse>(mediator => mediator.SendAsync<TestDeploymentAccountCommand, TestDeploymentAccountResponse>(new TestDeploymentAccountCommand { SpaceId = SpaceId, AccountType = AccountType.GoogleCloudAccount, Credentials = JsonSerializer.SerializeToElement(new GcpCredentials { JsonKey = key }) }), builder => { WithRedis(builder); builder.RegisterInstance(http.Object).As<ISquidHttpClientFactory>(); });

        response.Data.Successful.ShouldBe(expectSuccess, response.Data.Cause);
        google.Uri.ShouldBe("https://oauth2.googleapis.com/token");
        google.Body.ShouldStartWith("grant_type=urn%3Aietf%3Aparams%3Aoauth%3Agrant-type%3Ajwt-bearer&assertion=");

        var parts = Uri.UnescapeDataString(google.Body["grant_type=urn%3Aietf%3Aparams%3Aoauth%3Agrant-type%3Ajwt-bearer&assertion=".Length..]).Split('.');
        rsa.VerifyData(System.Text.Encoding.ASCII.GetBytes($"{parts[0]}.{parts[1]}"), FromBase64Url(parts[2]), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).ShouldBeTrue();
        System.Text.Encoding.UTF8.GetString(FromBase64Url(parts[0])).ShouldBe("""{"alg":"RS256","typ":"JWT"}""");
        System.Text.Encoding.UTF8.GetString(FromBase64Url(parts[1])).ShouldStartWith("""{"iss":"it@proj.iam.gserviceaccount.com","scope":"https://www.googleapis.com/auth/cloud-platform","aud":"https://oauth2.googleapis.com/token","iat":""");
        (response.Data.Cause + response.Data.Output).ShouldNotContain("PRIVATE KEY");
        (response.Data.Cause + response.Data.Output).ShouldNotContain("never-shown");

        if (!expectSuccess) response.Data.Cause.ShouldBe("Google rejected the key: invalid_grant — Invalid JWT Signature.. The key may have been deleted or disabled, or the service account no longer exists.");
    }

    // The builder the container hands out finds no squid-calamari on this host (it is in the API image only), so a GKE
    // target keeps gcloud exactly as before, even with a Google service account key; the native path is chosen only where
    // the binary ships.
    [Fact]
    public async Task ContainerBuiltContextScript_WithoutBundledSquidCalamari_KeepsGcloud()
    {
        if (File.Exists(KubernetesApiCredentialPlugin.BundledPath)) return;

        var key = JsonSerializer.Serialize(new Dictionary<string, string> { ["type"] = "service_account", ["client_email"] = "it@proj.iam.gserviceaccount.com", ["private_key"] = "-----BEGIN PRIVATE KEY-----\nX\n-----END PRIVATE KEY-----\n", ["token_uri"] = "https://oauth2.googleapis.com/token" });
        var endpoint = new KubernetesApiEndpointDto { ClusterUrl = "", ProviderType = KubernetesApiEndpointProviderType.GcpGke, ProviderConfig = JsonSerializer.Serialize(new KubernetesApiGcpGkeConfig { ClusterName = "gke", Project = "proj", Zone = "europe-west1-b" }) };
        var context = new Squid.Core.Services.DeploymentExecution.Transport.EndpointContext { TargetName = "gke", EndpointJson = JsonSerializer.Serialize(endpoint) };
        context.SetAccountData(AccountType.GoogleCloudAccount, JsonSerializer.Serialize(new GcpCredentials { JsonKey = key }), "account");

        var script = await Run<IKubernetesApiContextScriptBuilder, string>(builder => Task.FromResult(builder.WrapWithContext("true", new Squid.Core.Services.DeploymentExecution.Transport.ScriptContext { Endpoint = context, Syntax = Squid.Message.Models.Deployments.Execution.ScriptSyntax.Bash })));

        script.ShouldContain("KUBE_CREDENTIAL_PLUGIN=\"$(b64d '')\"");
        script.ShouldContain("gcloud container clusters get-credentials");
        script.ShouldContain("--container-api=$(b64d 'aHR0cHM6Ly9jb250YWluZXIuZ29vZ2xlYXBpcy5jb20v')", Case.Sensitive, "the Kubernetes Engine API endpoint is Google's own");
    }

    private static byte[] FromBase64Url(string value) => Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/').PadRight(value.Length + (4 - value.Length % 4) % 4, '='));

    private sealed class RecordingHandler(int status, string body) : HttpMessageHandler
    {
        public string Uri { get; private set; }
        public string Body { get; private set; }
        public string Authorization { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            (Uri, Body) = (request.RequestUri!.ToString(), await request.Content!.ReadAsStringAsync(cancellationToken));
            Authorization = request.Headers.TryGetValues("Authorization", out var values) ? values.Single() : null;

            return new HttpResponseMessage((System.Net.HttpStatusCode)status) { Content = new StringContent(body) };
        }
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
