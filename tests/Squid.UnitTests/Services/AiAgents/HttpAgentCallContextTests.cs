using Microsoft.AspNetCore.Http;
using Squid.Core.Services.AiAgents;

namespace Squid.UnitTests.Services.AiAgents;

public class HttpAgentCallContextTests
{
    [Fact]
    public void FirstMessage_IsSubmitted_AMessageEnteredWhileItIsInFlightIsNot_AndAfterItExitsTheNextOneIsAgain()
    {
        var context = new HttpAgentCallContext();
        var outer = new object();
        var nested = new object();

        context.Enter(outer).ShouldBeTrue();
        context.Enter(nested).ShouldBeFalse();
        context.Enter(outer).ShouldBeTrue("entering the same instance again gives the same answer");

        context.Exit(nested);
        context.Exit(outer);
        context.Exit(outer);

        context.Enter(new object()).ShouldBeTrue();
    }

    [Fact]
    public void AMessageDeclaredSubmitted_IsSubmittedWhileAnotherIsInFlight_AndExitingItClearsTheDeclaration()
    {
        var context = new HttpAgentCallContext();
        var driver = new object();
        var operation = new object();
        var undeclared = new object();

        context.Enter(driver).ShouldBeTrue();
        context.Submit(operation);

        context.Enter(operation).ShouldBeTrue("a plan driver's operation is gated like a top-level call");
        context.Enter(undeclared).ShouldBeFalse("only the declared instance is submitted");

        context.Exit(operation);

        context.Enter(operation).ShouldBeFalse("the declaration is gone once the operation exited");
    }

    [Fact]
    public void ADeclarationThatNeverEntered_IsClearedByExit()
    {
        var context = new HttpAgentCallContext();
        var driver = new object();
        var operation = new object();

        context.Enter(driver);
        context.Submit(operation);
        context.Exit(operation);

        context.Enter(operation).ShouldBeFalse();
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("retry-1", "retry-1")]
    [InlineData("", "")]
    public void Credentials_AreTheHeaderAsSent(string header, string expected)
    {
        var http = Http(header);

        var credentials = new HttpAgentCallContext(Accessor(http)).Credentials;

        credentials?.IdempotencyKey.ShouldBe(expected);
        (credentials == null).ShouldBe(header == null);
    }

    [Fact]
    public void WithoutAnHttpRequest_ThereAreNoCredentials()
    {
        new HttpAgentCallContext().Credentials.ShouldBeNull();
        new HttpAgentCallContext(Accessor(null)).Credentials.ShouldBeNull();
    }

    [Fact]
    public void AChildScopeOfTheSameRequest_GetsNoCredentials_TheRequestScopeKeepsThem()
    {
        var accessor = Accessor(Http("retry-1"));
        var requestScope = new HttpAgentCallContext(accessor);
        var childScope = new HttpAgentCallContext(accessor);

        requestScope.Credentials.IdempotencyKey.ShouldBe("retry-1");
        childScope.Credentials.ShouldBeNull();
        requestScope.Credentials.IdempotencyKey.ShouldBe("retry-1");
    }

    [Fact]
    public void MarkReplayed_SetsTheReplayHeader()
    {
        var http = Http(null);

        new HttpAgentCallContext(Accessor(http)).MarkReplayed();

        http.Response.Headers["Idempotent-Replayed"].ToString().ShouldBe("true");
    }

    private static DefaultHttpContext Http(string key)
    {
        var http = new DefaultHttpContext();

        if (key != null) http.Request.Headers["Idempotency-Key"] = key;

        return http;
    }

    private static IHttpContextAccessor Accessor(HttpContext http) => new HttpContextAccessor { HttpContext = http };
}
