using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.DeploymentExecution.OpenClaw;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.Http;
using Squid.Core.Services.Http.Clients;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.UnitTests.Services.Deployments.OpenClaw;

/// <summary>A token over cleartext http only warns (never refuses); a user-supplied regex can no longer hang a deployment.</summary>
public sealed class OpenClawGatewayHardeningTests
{
    private const string CatastrophicPattern = "(a+)+$";
    private static readonly string CatastrophicInput = new string('a', 40) + "!";

    private static string UniqueHttpUrl() => $"http://gw-{Guid.NewGuid():N}.internal:18789";

    // ── cleartext warning ──────────────────────────────────────────────────

    [Theory]
    [InlineData("http://gw.internal:18789/tools/invoke", "tok", true)]
    [InlineData("https://gw.internal/tools/invoke", "tok", false)]
    [InlineData("http://gw.internal/tools/invoke", "", false)]
    [InlineData("http://gw.internal/tools/invoke", null, false)]
    [InlineData("http://localhost:18789/tools/invoke", "tok", false)]
    [InlineData("http://127.0.0.1:18789/tools/invoke", "tok", false)]
    [InlineData("not a url", "tok", false)]
    public void WarnIfCleartext_OnlyForARemoteHttpGatewayCarryingAToken(string url, string token, bool warns)
    {
        OpenClawCleartextWarning.WarnIfCleartext(url, token).ShouldBe(warns);
    }

    [Fact]
    public async Task HealthCheck_OverHttp_WarnsButStillProbes()
    {
        var url = UniqueHttpUrl();
        var factory = new Mock<ISquidHttpClientFactory>();
        factory.Setup(f => f.CreateClient(It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<Dictionary<string, string>>())).Returns(() => new HttpClient(new Ok()));
        var strategy = new OpenClawHealthCheckStrategy(Mock.Of<IDeploymentAccountDataProvider>(), factory.Object);

        var result = await strategy.ProbeGatewayAsync(url, "tok", TimeSpan.FromSeconds(5), CancellationToken.None);

        result.Healthy.ShouldBeTrue(customMessage: "an http gateway that works today must keep working: warn, never refuse.");
        OpenClawCleartextWarning.HasWarned(new Uri(url).Authority).ShouldBeTrue();
    }

    [Fact]
    public async Task Client_InvokeTool_OverHttp_WarnsButStillSends()
    {
        var url = UniqueHttpUrl();
        var factory = new Mock<ISquidHttpClientFactory>();
        var sent = false;
        factory.Setup(f => f.PostAsJsonAsync<System.Text.Json.JsonElement>(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>(), It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<bool>(), It.IsAny<bool>()))
            .Callback(() => sent = true).ReturnsAsync(System.Text.Json.JsonDocument.Parse("""{"ok":true}""").RootElement);

        await new OpenClawClient(factory.Object).InvokeToolAsync(url, "tok", "t", "json", null, null, TimeSpan.FromSeconds(5), CancellationToken.None);

        sent.ShouldBeTrue();
        OpenClawCleartextWarning.HasWarned(new Uri(url).Authority).ShouldBeTrue();
    }

    [Fact]
    public async Task Client_Hooks_OverHttp_Warn()
    {
        var url = UniqueHttpUrl();
        var factory = new Mock<ISquidHttpClientFactory>();
        factory.Setup(f => f.PostAsJsonAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>(), It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<bool>())).ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK));

        await new OpenClawClient(factory.Object).WakeAsync(url, "tok", "hi", null, TimeSpan.FromSeconds(5), CancellationToken.None);

        OpenClawCleartextWarning.HasWarned(new Uri(url).Authority).ShouldBeTrue();
    }

    [Fact]
    public async Task Client_ChatCompletion_OverHttp_Warns()
    {
        var url = UniqueHttpUrl();
        var factory = new Mock<ISquidHttpClientFactory>();
        factory.Setup(f => f.PostAsJsonAsync(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>(), It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<bool>())).ReturnsAsync(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("") });

        await new OpenClawClient(factory.Object).ChatCompletionAsync(new OpenClawChatRequest(url, "tok", new List<OpenClawChatMessage>(), "m", null, null, null, null, null, TimeSpan.FromSeconds(5)), CancellationToken.None);

        OpenClawCleartextWarning.HasWarned(new Uri(url).Authority).ShouldBeTrue();
    }

    // ── regex timeout ──────────────────────────────────────────────────────

    [Theory]
    [InlineData("equals", true)]
    [InlineData("contains", true)]
    public void EvaluateAssertion_NormalOperatorsUnchanged(string op, bool expected)
    {
        OpenClawExecutionStrategy.EvaluateAssertion("done", op, op == "equals" ? "done" : "on").ShouldBe(expected);
    }

    [Fact]
    public void MatchesPattern_ValidPattern_StillMatchesIgnoringCase()
    {
        OpenClawExecutionStrategy.MatchesPattern("Status: COMPLETE", "complete", "p").ShouldBeTrue();
        OpenClawExecutionStrategy.MatchesPattern("Status: running", "complete", "p").ShouldBeFalse();
    }

    [Fact]
    public void MatchesPattern_CatastrophicPattern_IsAbandonedWithAClearError()
    {
        var watch = Stopwatch.StartNew();

        var ex = Should.Throw<PatternTimeoutException>(() => OpenClawExecutionStrategy.MatchesPattern(CatastrophicInput, CatastrophicPattern, "assertion pattern"));

        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30));
        ex.Message.ShouldContain("assertion pattern");
        ex.Message.ShouldContain(CatastrophicPattern);
        ex.Message.ShouldContain("Simplify");
    }

    [Fact]
    public async Task Assert_CatastrophicMatchesPattern_FailsTheActionInsteadOfHanging()
    {
        var request = new ScriptExecutionRequest
        {
            ActionType = SpecialVariables.ActionTypes.OpenClawAssert,
            ActionProperties = new Dictionary<string, string>
            {
                [SpecialVariables.OpenClaw.PropOperator] = "matches",
                [SpecialVariables.OpenClaw.PropExpected] = CatastrophicPattern,
                [SpecialVariables.OpenClaw.PropSourceVariable] = "src"
            },
            Variables = new List<VariableDto> { new() { Name = "src", Value = CatastrophicInput } }
        };

        var result = await new OpenClawExecutionStrategy(Mock.Of<ISquidHttpClientFactory>()).ExecuteScriptAsync(request, CancellationToken.None);

        result.Success.ShouldBeFalse();
        result.ExitCode.ShouldBe(1);
        string.Join("\n", result.LogLines).ShouldContain("took longer than");
    }

    [Fact]
    public async Task WaitSession_CatastrophicSuccessPattern_FailsTheActionInsteadOfHanging()
    {
        var factory = new Mock<ISquidHttpClientFactory>();
        factory.Setup(f => f.PostAsJsonAsync<System.Text.Json.JsonElement>(It.IsAny<string>(), It.IsAny<object>(), It.IsAny<CancellationToken>(), It.IsAny<TimeSpan?>(), It.IsAny<bool>(), It.IsAny<Dictionary<string, string>>(), It.IsAny<bool>(), It.IsAny<bool>()))
            .ReturnsAsync(System.Text.Json.JsonDocument.Parse("{\"ok\":true,\"result\":\"" + CatastrophicInput + "\"}").RootElement);
        var request = new ScriptExecutionRequest
        {
            ActionType = SpecialVariables.ActionTypes.OpenClawWaitSession,
            ActionProperties = new Dictionary<string, string>
            {
                [SpecialVariables.OpenClaw.PropSuccessPattern] = CatastrophicPattern,
                [SpecialVariables.OpenClaw.PropMaxWaitSeconds] = "30"
            },
            Variables = new List<VariableDto> { new() { Name = SpecialVariables.OpenClaw.BaseUrl, Value = "https://gw.example" } }
        };

        var result = await new OpenClawExecutionStrategy(factory.Object).ExecuteScriptAsync(request, CancellationToken.None);

        result.Success.ShouldBeFalse();
        string.Join("\n", result.LogLines).ShouldContain("success pattern");
    }

    private sealed class Ok : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
    }
}
