using System.Net.Http;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Moq;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Caching.Redis;
using Squid.Core.Services.DeploymentExecution.Kubernetes;
using Squid.Core.Services.DeploymentExecution.Transport;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Http;
using Squid.Message.Commands.Deployments.Account;
using Squid.Message.Enums;
using Squid.Message.Enums.Caching;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Deployments.Machine;
using StackExchange.Redis;

namespace Squid.IntegrationTests.Services.Account;

/// <summary>
/// Real Postgres, real DI, real at-rest encryption: whitespace pasted around an AWS access key, secret key or role ARN is
/// removed when the account is created or edited, an account already stored with it is used trimmed (Test connection
/// signs with the trimmed key and says it ignored the whitespace; the kubectl context script carries the trimmed key),
/// and re-saving such an account stores it trimmed.
/// </summary>
[Collection(Squid.IntegrationTests.Helpers.SharedRedisCollection.Name)]
public class IntegrationAccountKeyWhitespace : IntegrationTestBase<IntegrationAccountKeyWhitespace>
{
    private const int SpaceId = 871;
    private const string AccessKey = "AKIAWHITESPACE0001";
    private const string Secret = "whitespace-secret-5d1e";

    public IntegrationAccountKeyWhitespace() : base("AccountKeyWhitespace", "squid_it_account_key_whitespace")
    {
    }

    private static readonly Lazy<ConnectionMultiplexer> Redis = new(() => ConnectionMultiplexer.Connect(System.Environment.GetEnvironmentVariable("SQUID_TEST_REDIS_CONN_STRING") ?? "127.0.0.1:6379,password=,ssl=False,abortConnect=False,syncTimeout=5000"));

    private Task<int> CreateAsync(AccountType type, string credentialsJson) => Run<IDeploymentAccountService, int>(async service => (await service.CreateAsync(new CreateDeploymentAccountCommand { SpaceId = SpaceId, Name = $"aws-{Guid.NewGuid():N}", AccountType = type, Credentials = JsonDocument.Parse(credentialsJson).RootElement }, CancellationToken.None)).DeploymentAccount.Id);

    // What the provider hands back decrypted, read as raw JSON (not through the converter, which trims on read).
    private Task<string> StoredJsonAsync(int id) => Run<IDeploymentAccountDataProvider, string>(async provider => (await provider.GetAccountByIdAsync(id)).Credentials);

    private Task<string> RawColumnAsync(int id) => Run<IRepository, string>(async repository => (await repository.QueryNoTracking<DeploymentAccount>(a => a.Id == id).SingleAsync()).Credentials);

    // An account saved before trimming existed: written straight through the provider, which encrypts it as is.
    private Task<int> InsertLegacyAsync(string credentialsJson) => Run<IDeploymentAccountDataProvider, int>(async provider =>
    {
        var entity = new DeploymentAccount { SpaceId = SpaceId, Name = $"legacy-{Guid.NewGuid():N}", Slug = $"account-{Guid.NewGuid():N}", AccountType = AccountType.AmazonWebServicesAccount, Credentials = credentialsJson };

        await provider.AddAccountAsync(entity, forceSave: true);

        return entity.Id;
    });

    [Fact]
    public async Task Create_KeysAndArnWithWhitespace_AreStoredTrimmed_AndEncrypted()
    {
        var id = await CreateAsync(AccountType.AmazonWebServicesRoleAccount, $$"""{"accessKey":" {{AccessKey}}\n","secretKey":"\t{{Secret}}\r\n","roleArn":"arn:aws:iam::123456789012:role/deployer\u00A0","externalId":" ext-1 "}""");

        (await StoredJsonAsync(id)).ShouldBe($$"""{"accessKey":"{{AccessKey}}","secretKey":"{{Secret}}","roleArn":"arn:aws:iam::123456789012:role/deployer","sessionDuration":null,"externalId":"ext-1"}""");
        (await RawColumnAsync(id)).ShouldNotContain(Secret);
    }

    [Fact]
    public async Task Update_AKeyWithWhitespace_IsStoredTrimmed()
    {
        var id = await CreateAsync(AccountType.AmazonWebServicesAccount, """{"accessKey":"AKIAOLD","secretKey":"old-secret"}""");

        await Run<IDeploymentAccountService>(service => service.UpdateAsync(new UpdateDeploymentAccountCommand { Id = id, SpaceId = SpaceId, Credentials = JsonDocument.Parse($$"""{"accessKey":"{{AccessKey}} ","secretKey":"\n{{Secret}}\n"}""").RootElement }, CancellationToken.None));

        (await StoredJsonAsync(id)).ShouldBe($$"""{"accessKey":"{{AccessKey}}","secretKey":"{{Secret}}"}""");
    }

    [Fact]
    public async Task LegacyAccountWithWhitespace_TestConnection_SignsWithTheTrimmedKey_AndSaysSo_ThenASaveStoresItTrimmed()
    {
        var id = await InsertLegacyAsync($$"""{"accessKey":"{{AccessKey}}\r\n","secretKey":" {{Secret}}\n"}""");
        var sts = new RecordingHandler();
        var http = new Mock<ISquidHttpClientFactory>();
        http.Setup(f => f.CreateClient(It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<Dictionary<string, string>>())).Returns(() => new HttpClient(sts, disposeHandler: false));

        var response = await Run<IMediator, TestDeploymentAccountResponse>(mediator => mediator.SendAsync<TestSavedDeploymentAccountCommand, TestDeploymentAccountResponse>(new TestSavedDeploymentAccountCommand { SpaceId = SpaceId, AccountId = id }), builder => { WithRedis(builder); builder.RegisterInstance(http.Object).As<ISquidHttpClientFactory>(); });

        response.Data.Successful.ShouldBeTrue(response.Data.Cause);
        sts.Authorization.ShouldStartWith($"AWS4-HMAC-SHA256 Credential={AccessKey}/");
        response.Data.Cause.ShouldBe("AWS accepted the credentials as arn:aws:iam::123456789012:user/ci. Note: AccessKey, SecretKey had leading or trailing whitespace (a space, tab, line break or non-breaking space), which is never part of such a value, so Squid ignored it. Save the account to store the value without it.");
        (response.Data.Cause + response.Data.Output).ShouldNotContain(Secret);

        await Run<IDeploymentAccountService>(service => service.UpdateAsync(new UpdateDeploymentAccountCommand { Id = id, SpaceId = SpaceId, Name = "re-saved" }, CancellationToken.None));

        (await StoredJsonAsync(id)).ShouldBe($$"""{"accessKey":"{{AccessKey}}","secretKey":"{{Secret}}"}""");
    }

    // The context script the container builds for a target that uses such an account carries the trimmed key.
    [Fact]
    public async Task LegacyAccountWithWhitespace_ContextScript_CarriesTheTrimmedKey()
    {
        var id = await InsertLegacyAsync($$"""{"accessKey":" {{AccessKey}}","secretKey":"{{Secret}}\n"}""");
        var stored = await StoredJsonAsync(id);
        var endpoint = new KubernetesApiEndpointDto { ClusterUrl = "https://k8s.example.com", ProviderType = KubernetesApiEndpointProviderType.AwsEks, ProviderConfig = JsonSerializer.Serialize(new KubernetesApiAwsEksConfig { ClusterName = "prod", Region = "ap-east-1" }) };
        var context = new EndpointContext { TargetName = "eks", EndpointJson = JsonSerializer.Serialize(endpoint) };
        context.SetAccountData(AccountType.AmazonWebServicesAccount, stored, "account");

        var script = await Run<IKubernetesApiContextScriptBuilder, string>(builder => Task.FromResult(builder.WrapWithContext("true", new ScriptContext { Endpoint = context, Syntax = Squid.Message.Models.Deployments.Execution.ScriptSyntax.Bash })));

        script.ShouldContain($"AWS_STATIC_ACCESS_KEY=\"$(b64d '{B64(AccessKey)}')\"");
        script.ShouldContain($"b64d '{B64(Secret)}' > \"$CRED_FILE\"");
        script.ShouldNotContain(B64(" " + AccessKey));
    }

    private static string B64(string value) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(value));

    private static void WithRedis(ContainerBuilder builder)
    {
        builder.RegisterInstance(Redis.Value).Keyed<ConnectionMultiplexer>(RedisServer.System).ExternallyOwned();
        builder.RegisterInstance(Redis.Value).Keyed<ConnectionMultiplexer>(RedisServer.Vector).ExternallyOwned();
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public string Authorization { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Authorization = request.Headers.TryGetValues("Authorization", out var values) ? values.Single() : null;

            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent("""<GetCallerIdentityResponse xmlns="https://sts.amazonaws.com/doc/2011-06-15/"><GetCallerIdentityResult><Arn>arn:aws:iam::123456789012:user/ci</Arn></GetCallerIdentityResult></GetCallerIdentityResponse>""") });
        }
    }
}
