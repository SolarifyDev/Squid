using System.Linq;
using System.Net.Http;
using System.Text.Json;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Deployments.Account.Exceptions;
using Squid.Core.Services.Deployments.Account.Testing;
using Squid.Core.Services.Deployments.Usage;
using Squid.Core.Services.Machines.Connectivity;
using Squid.Core.Settings.Machines;
using Squid.Message.Commands.Deployments.Account;
using Squid.Message.Enums;
using Squid.Message.Models.Connectivity;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Deployments.Usage;

namespace Squid.UnitTests.Services.Deployments.Account.Testing;

public class AccountConnectionTesterTests
{
    private readonly Mock<IDeploymentAccountDataProvider> _accounts = new();
    private readonly Mock<IResourceUsageFinder> _usages = new();
    private readonly Mock<ITargetConnectionTester> _targets = new();

    private sealed class RecordingTester(AccountType type, Func<object, CancellationToken, Task<ConnectionTestResult>> test) : IAccountCredentialTester
    {
        public object Seen { get; private set; }

        public bool CanTest(AccountType accountType) => accountType == type;

        public Task<ConnectionTestResult> TestAsync(object credentials, CancellationToken ct) { Seen = credentials; return test(credentials, ct); }
    }

    private AccountConnectionTester Sut(params IAccountCredentialTester[] testers) => new(testers, _accounts.Object, _usages.Object, _targets.Object, new AccountConnectionTestSetting { TimeoutSeconds = 1 });

    private static Task<ConnectionTestResult> Pass(object _, CancellationToken __) => Task.FromResult(new ConnectionTestResult { Successful = true, Cause = "ok" });

    [Fact]
    public async Task Draft_IsHandedToTheTesterForItsType()
    {
        var tester = new RecordingTester(AccountType.AmazonWebServicesAccount, Pass);

        var result = await Sut(tester).TestDraftAsync(new TestDeploymentAccountCommand { SpaceId = 1, AccountType = AccountType.AmazonWebServicesAccount, Credentials = JsonDocument.Parse("""{"accessKey":"AKIA","secretKey":"s"}""").RootElement }, CancellationToken.None);

        result.Successful.ShouldBeTrue();
        tester.Seen.ShouldBeOfType<AwsCredentials>().AccessKey.ShouldBe("AKIA");
    }

    [Theory]
    [InlineData(AccountType.Token)]
    [InlineData(AccountType.UsernamePassword)]
    [InlineData(AccountType.OpenClawGateway)]
    public async Task CredentialThatOnlyAClusterCanProve_SaysSo_AndPointsAtTheTargets(AccountType type)
    {
        var result = await Sut(new RecordingTester(AccountType.AmazonWebServicesAccount, Pass)).TestDraftAsync(new TestDeploymentAccountCommand { SpaceId = 1, AccountType = type, Credentials = JsonDocument.Parse("{}").RootElement }, CancellationToken.None);

        result.Successful.ShouldBeFalse();
        result.Verifiable.ShouldBeFalse();
        result.Cause.ShouldContain("Test the targets that use this account");
    }

    [Fact]
    public async Task TesterThatDoesNotAnswerInTime_IsCutOff_WithAPlainCause()
    {
        var hanging = new RecordingTester(AccountType.GoogleCloudAccount, async (_, ct) => { await Task.Delay(Timeout.Infinite, ct); return null; });

        var result = await Sut(hanging).TestDraftAsync(new TestDeploymentAccountCommand { SpaceId = 1, AccountType = AccountType.GoogleCloudAccount }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(30));

        result.Successful.ShouldBeFalse();
        result.Cause.ShouldBe("The sign-in service did not answer within 1 seconds: check the network and the proxy.");
    }

    [Fact]
    public async Task UnreachableService_IsReportedInPlainLanguage()
    {
        var unreachable = new RecordingTester(AccountType.AzureServicePrincipal, (_, _) => throw new HttpRequestException("No such host is known. (login.microsoftonline.com:443)"));

        var result = await Sut(unreachable).TestDraftAsync(new TestDeploymentAccountCommand { SpaceId = 1, AccountType = AccountType.AzureServicePrincipal }, CancellationToken.None);

        result.Cause.ShouldStartWith("The sign-in service could not be reached: No such host is known.");
    }

    [Fact]
    public async Task Saved_WithUnsavedEdits_UsesTheStoredSecretTheEditLeftOut()
    {
        _accounts.Setup(a => a.GetAccountByIdAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(new DeploymentAccount { Id = 7, SpaceId = 1, AccountType = AccountType.AmazonWebServicesAccount, Credentials = DeploymentAccountCredentialsConverter.Serialize(new AwsCredentials { AccessKey = "AKIA-OLD", SecretKey = "stored-secret" }) });
        var tester = new RecordingTester(AccountType.AmazonWebServicesAccount, Pass);

        await Sut(tester).TestSavedAsync(new TestSavedDeploymentAccountCommand { SpaceId = 1, AccountId = 7, Credentials = JsonDocument.Parse("""{"accessKey":"AKIA-NEW","secretKey":""}""").RootElement }, CancellationToken.None);

        var tested = tester.Seen.ShouldBeOfType<AwsCredentials>();
        tested.AccessKey.ShouldBe("AKIA-NEW");
        tested.SecretKey.ShouldBe("stored-secret");
    }

    [Fact]
    public async Task Saved_InAnotherSpace_IsNotFound()
    {
        _accounts.Setup(a => a.GetAccountByIdAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(new DeploymentAccount { Id = 7, SpaceId = 2, AccountType = AccountType.Token });

        await Should.ThrowAsync<DeploymentAccountNotFoundException>(() => Sut().TestSavedAsync(new TestSavedDeploymentAccountCommand { SpaceId = 1, AccountId = 7 }, CancellationToken.None));
    }

    [Fact]
    public async Task Targets_RunsTheCheckOfEachTargetThatUsesTheAccount_AndNothingElse()
    {
        _accounts.Setup(a => a.GetAccountByIdAsync(7, It.IsAny<CancellationToken>())).ReturnsAsync(new DeploymentAccount { Id = 7, SpaceId = 1, AccountType = AccountType.Token });
        _usages.Setup(u => u.FindAccountUsagesAsync(It.Is<IReadOnlyCollection<int>>(ids => ids.Single() == 7), It.IsAny<CancellationToken>())).ReturnsAsync(new List<ResourceUsage>
        {
            new() { ResourceId = 7, UsedByKind = ResourceUsageFinder.DeploymentTarget, UsedById = 11, UsedByName = "k8s-a" },
            new() { ResourceId = 7, UsedByKind = "machine policy", UsedById = 3, UsedByName = "Default" }
        });
        _targets.Setup(t => t.TestSavedAsync(11, 1, It.IsAny<CancellationToken>())).ReturnsAsync(new ConnectionTestResult { Successful = true });

        var results = await Sut().TestTargetsAsync(new TestDeploymentAccountTargetsCommand { SpaceId = 1, AccountId = 7 }, CancellationToken.None);

        var only = results.ShouldHaveSingleItem();
        only.MachineId.ShouldBe(11);
        only.MachineName.ShouldBe("k8s-a");
        only.Result.Successful.ShouldBeTrue();
    }
}
