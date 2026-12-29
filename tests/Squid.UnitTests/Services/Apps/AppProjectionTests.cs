using System.Linq;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Apps;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Message.Enums;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Apps;

public class AppProjectionTests
{
    private const int ServerId = 41;
    private const string OnThatServer = """{"SpecificMachineIds":[41]}""";

    private readonly Machine _server = AppServerRulesTests.Server(ServerId);

    private static AppPublish Publish(int id, string version, string state, PublishOutcome outcome = null) => new(id, 7, 5, id * 10, version, id * 100, state, outcome == null ? null : PublishOutcomeJson.With(null, outcome), OnThatServer, DateTimeOffset.UnixEpoch.AddDays(id));

    private static PublishOutcome AnsweringOn(int port, string host = "10.0.0.8") => new() { MachineId = ServerId, Port = port, Host = host };

    private static PublishOutcome FailedWith(string code, string detail = null) => new() { MachineId = ServerId, FailureCode = code, FailureDetail = detail };

    private AppDto Describe(AppPublish latest, AppPublish online, string recipe = "static-site", params AppInputValue[] inputs)
    {
        var project = new Project { Id = 7, Name = "Shop", Slug = "shop", Json = new PublishedProjectMarker("acme.shop", recipe, "hash").ToJson(null) };

        return AppProjection.Describe<AppDto>(new AppProjection.AppFacts(project, latest, online, new Dictionary<int, Machine> { [ServerId] = _server }, inputs));
    }

    [Fact]
    public void AnAppThatWorks_IsOnline_AtTheAddressItsScriptReported()
    {
        var publish = Publish(1, "1.0.0", TaskState.Success, AnsweringOn(20005));

        Describe(publish, publish).ShouldSatisfyAllConditions(
            a => a.Status.ShouldBe(AppStatus.Online),
            a => a.Address.ShouldBe("http://10.0.0.8:20005"),
            a => a.Version.ShouldBe("1.0.0"),
            a => a.Servers.Single().Id.ShouldBe(ServerId),
            a => a.Problem.ShouldBeNull(),
            a => a.Kind.ShouldBe("static-site"),
            a => a.Slug.ShouldBe("shop"),
            a => a.CanPublish.ShouldBeTrue());
    }

    [Theory]
    [InlineData(AppHttpsStates.Ready, null, ServerId, "https://shop.example.com", "ready")]
    [InlineData(AppHttpsStates.Waiting, null, ServerId, "http://10.0.0.8:20005", "waiting")]
    [InlineData(AppHttpsStates.Failed, "limit_reached", ServerId, "http://10.0.0.8:20005", "failed")]
    [InlineData(AppHttpsStates.Ready, null, ServerId + 1, "http://10.0.0.8:20005", null)]       // of where it was before
    public void TheHttpsAddress_IsShownAsTheAddress_OnlyOnceItAnswers(string state, string code, int machineId, string address, string shown)
    {
        var publish = Publish(1, "1.0.0", TaskState.Success, AnsweringOn(20005));
        var project = new Project { Id = 7, Name = "Shop", Json = new PublishedProjectMarker("acme.shop", "dockerfile", "hash").ToJson(null) };
        var https = new Squid.Core.Persistence.Entities.Apps.AppAddress { MachineId = machineId, Host = "shop.example.com", State = state, ProblemCode = code };

        var app = AppProjection.Describe<AppDto>(new AppProjection.AppFacts(project, publish, publish, new Dictionary<int, Machine> { [ServerId] = _server }, [], https));

        (app.Address, app.Https?.State, app.Https?.Address).ShouldBe((address, shown, shown == null ? null : "https://shop.example.com"));
        (app.Https?.Message != null).ShouldBe(code != null);
    }

    [Theory]
    [InlineData(ServerId, true)]
    [InlineData(ServerId + 1, false)]
    public void AServerTheCallerMayNotSee_IsNoticed(int visibleServerId, bool expected)
    {
        var publish = Publish(1, "1.0.0", TaskState.Success, AnsweringOn(20005));
        var facts = new AppProjection.AppFacts(new Project(), publish, publish, new Dictionary<int, Machine> { [visibleServerId] = _server }, []);

        AppProjection.SeesEveryServer(facts).ShouldBe(expected);
    }

    [Fact]
    public void TheStatus_IsSentAsItsName()
    {
        System.Text.Json.JsonSerializer.Serialize(AppStatus.NeedsAttention).ShouldBe("\"NeedsAttention\"");
    }

    [Fact]
    public void ABrokenNewVersion_NeedsAttention_AndTheOldOneIsStillWhereItWas()
    {
        var app = Describe(Publish(3, "1.0.2", TaskState.Failed, FailedWith(PublishFailureCodes.PortMismatch, "3000")), Publish(2, "1.0.1", TaskState.Success, AnsweringOn(20005)));

        app.Status.ShouldBe(AppStatus.NeedsAttention);
        app.Version.ShouldBe("1.0.1");
        app.Address.ShouldBe("http://10.0.0.8:20005");
        app.Problem.ShouldSatisfyAllConditions(p => p.Code.ShouldBe(PublishFailureCodes.PortMismatch), p => p.Detail.ShouldBe("3000"), p => p.Version.ShouldBe("1.0.2"));
    }

    [Theory]
    [InlineData(TaskState.Pending, AppStatus.Publishing, null)]
    [InlineData(TaskState.Executing, AppStatus.Publishing, null)]
    [InlineData(TaskState.Cancelling, AppStatus.Publishing, null)]
    [InlineData(TaskState.Failed, AppStatus.NotOnline, PublishFailureCodes.Unknown)]
    [InlineData(TaskState.Cancelled, AppStatus.NotOnline, AppProblemCodes.Cancelled)]
    [InlineData(TaskState.TimedOut, AppStatus.NotOnline, AppProblemCodes.TimedOut)]
    [InlineData(TaskState.Paused, AppStatus.NotOnline, AppProblemCodes.Waiting)]
    public void AFirstPublish_ThatHasNotWorkedYet_HasNoAddress(string state, AppStatus expected, string problem)
    {
        var app = Describe(Publish(1, "1.0.0", state), online: null);

        app.Status.ShouldBe(expected);
        app.Address.ShouldBeNull();
        app.Version.ShouldBeNull();
        app.Problem?.Code.ShouldBe(problem);
        (app.Problem == null).ShouldBe(problem == null);
    }

    [Fact]
    public void AnAppThatWasNeverPublished_IsNotOnline() => Describe(null, null).Status.ShouldBe(AppStatus.NotOnline);

    [Fact]
    public void AnOnlineAppWhoseServerIsGone_NeedsAttention()
    {
        _server.HealthStatus = MachineHealthStatus.Unavailable;

        var publish = Publish(1, "1.0.0", TaskState.Success, AnsweringOn(20005));
        var app = Describe(publish, publish);

        app.Status.ShouldBe(AppStatus.NeedsAttention);
        app.Problem.Code.ShouldBe(AppProblemCodes.ServerUnreachable);
    }

    [Theory]
    [InlineData("""{"CommunicationStyle":"Ssh","Host":"shop.example.com","Port":"22"}""", "http://shop.example.com:20005")]
    [InlineData("""{"CommunicationStyle":"TentacleListening","Uri":"https://192.0.2.7:10933/"}""", "http://192.0.2.7:20005")]
    [InlineData("""{"CommunicationStyle":"TentaclePolling","SubscriptionId":"abc"}""", "http://10.0.0.8:20005")]
    [InlineData("""{"CommunicationStyle":"Ssh","Host":"2001:db8::7"}""", "http://[2001:db8::7]:20005")]
    public void TheHost_IsTheOneSquidReachesTheServerAt_ElseTheOneTheServerReported(string endpoint, string expected)
    {
        _server.Endpoint = endpoint;

        var publish = Publish(1, "1.0.0", TaskState.Success, AnsweringOn(20005));

        Describe(publish, publish).Address.ShouldBe(expected);
    }

    [Theory]
    [InlineData("8080", "http://shop.example.com:8080")]
    [InlineData("auto", null)]
    public void AnAppPublishedBeforeScriptsReportedTheirPort_HasTheOneItWasGiven(string stored, string expected)
    {
        _server.Endpoint = """{"CommunicationStyle":"Ssh","Host":"shop.example.com"}""";

        var publish = Publish(1, "1.0.0", TaskState.Success);

        Describe(publish, publish, inputs: [new AppInputValue(0, "5", "Squid.Publish.Input.hostPort", stored), new AppInputValue(0, "6", "Squid.Publish.Input.hostPort", "9999")]).Address.ShouldBe(expected);
    }

    [Fact]
    public void AnAppOnKubernetes_IsShown_ButNotPublishedFromHere() => Describe(null, null, recipe: "kubernetes-containers").CanPublish.ShouldBeFalse();
}
