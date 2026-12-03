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
