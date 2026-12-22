using System.Linq;
using System.Net;
using System.Net.Http;
using Squid.Api.Assistant.Runs;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Models.Exceptions;

namespace Squid.UnitTests.Assistant.Runs;

/// <summary>When a failed model call is tried again and how long it waits: the pure rules, and the provider's advice (<c>Retry-After</c>, <c>x-should-retry</c>) as a response carries it.</summary>
public class AssistantModelRetryTests
{
    public static IEnumerable<object[]> Retried() =>
    [
        [new ModelUnreachableException("reset")],
        [new ModelConnectionLostException("reset")],
        [new ModelStreamEndedEarlyException()],
        [new ModelRateLimitedException()],
        [new ModelServerErrorException(500)],
        [new ModelServerErrorException(503)],
        [new ModelServerErrorException(529)],
        [new ModelServerErrorException(null)],
        [new ModelResponseInvalidException("HTTP 408", 408)],
        [new ModelResponseInvalidException("HTTP 409", 409)]
    ];

    public static IEnumerable<object[]> NeverRetried() =>
    [
        [new ModelResponseInvalidException("HTTP 400", 400)],
        [new ModelUnauthorizedException(401)],
        [new ModelUnauthorizedException(403)],
        [new ModelNotFoundException()],
        [new ModelResponseInvalidException("HTTP 413", 413)],
        [new ModelResponseInvalidException("HTTP 422", 422)],
        [new ModelRedirectedException(307)],
        [new ModelResponseInvalidException("the answer's text is longer than 2 MB")],
        [new InvalidOperationException("not a model failure")]
    ];

    [Theory]
    [MemberData(nameof(Retried))]
    public void AFailureAMomentLaterMayFix_IsRetried(Exception failure) => AssistantModelRetry.IsRetryable(failure).ShouldBeTrue();

    [Theory]
    [MemberData(nameof(NeverRetried))]
    public void AFailureAskingAgainCannotFix_IsNeverRetried(Exception failure) => AssistantModelRetry.IsRetryable(failure).ShouldBeFalse();

    [Theory]
    [MemberData(nameof(NeverRetried))]
    public void XShouldRetryTrue_NeverRevivesAStatusThatIsNeverRetried(Exception failure)
    {
        if (failure is ModelCallException call) call.RetryAdvice = new ModelRetryAdvice(null, true);

        AssistantModelRetry.IsRetryable(failure).ShouldBeFalse();
    }

    [Fact]
    public void XShouldRetryFalse_StopsARetryOfAnyFailure()
    {
        foreach (var failure in Retried().Select(r => (ModelCallException)r[0]))
        {
            failure.RetryAdvice = new ModelRetryAdvice(null, false);

            AssistantModelRetry.IsRetryable(failure).ShouldBeFalse(failure.GetType().Name);
        }
    }

    [Fact]
    public void XShouldRetryTrue_AllowsAStatusThatIsNotListedEitherWay()
    {
        var other = new ModelResponseInvalidException("HTTP 402", 402);

        AssistantModelRetry.IsRetryable(other).ShouldBeFalse();

        other.RetryAdvice = new ModelRetryAdvice(null, true);

        AssistantModelRetry.IsRetryable(other).ShouldBeTrue();
    }

    [Fact]
    public void ARetryIsAllowedFiveTimes_NotASixth_AndNeverOnceTheRunIsCancelled()
    {
        var failure = new ModelServerErrorException(503);

        AssistantModelRetry.CanRetry(failure, 5, CancellationToken.None).ShouldBeTrue();
        AssistantModelRetry.CanRetry(failure, 6, CancellationToken.None).ShouldBeFalse();
        AssistantModelRetry.CanRetry(failure, 1, new CancellationToken(true)).ShouldBeFalse();
    }

    [Theory]
    [InlineData(1, 1.0, 0.0)]
    [InlineData(2, 2.0, 0.0)]
    [InlineData(3, 4.0, 0.0)]
    [InlineData(5, 16.0, 0.0)]
    [InlineData(6, 30.0, 0.0)]
    [InlineData(20, 30.0, 0.0)]
    [InlineData(1, 0.5, 0.999999)]
    [InlineData(6, 15.0, 0.999999)]
    public void TheBackoffDoublesFromOneSecondToThirty_AndJitterTakesAwayUpToHalfOfIt(int retry, double seconds, double jitter) => AssistantModelRetry.WaitFor(new ModelServerErrorException(503), retry, jitter).TotalSeconds.ShouldBe(seconds, 0.001);

    [Fact]
    public void RetryAfter_IsFollowed_CappedAtTwoMinutes_AndNeverJittered()
    {
        Wait(7).ShouldBe(TimeSpan.FromSeconds(7));
        Wait(0).ShouldBe(TimeSpan.Zero);
        Wait(3600).ShouldBe(TimeSpan.FromMinutes(2));

        static TimeSpan Wait(int seconds) => AssistantModelRetry.WaitFor(new ModelRateLimitedException { RetryAdvice = new ModelRetryAdvice(TimeSpan.FromSeconds(seconds), null) }, 3, 0.9);
    }

    [Fact]
    public void EveryRetriedFailure_HasAStableReason()
    {
        AssistantModelRetry.ReasonOf(new ModelRateLimitedException()).ShouldBe("rate_limited");
        AssistantModelRetry.ReasonOf(new ModelServerErrorException(529)).ShouldBe("server_error");
        AssistantModelRetry.ReasonOf(new ModelUnreachableException("x")).ShouldBe("unreachable");
        AssistantModelRetry.ReasonOf(new ModelConnectionLostException("x")).ShouldBe("connection_lost");
        AssistantModelRetry.ReasonOf(new ModelStreamEndedEarlyException()).ShouldBe("stream_ended_early");
        AssistantModelRetry.ReasonOf(new ModelResponseInvalidException("HTTP 408", 408)).ShouldBe("request_timeout");
        AssistantModelRetry.ReasonOf(new ModelResponseInvalidException("HTTP 409", 409)).ShouldBe("conflict");
    }

    [Theory]
    [InlineData("7", 7)]
    [InlineData("0", 0)]
    public void ARetryAfterInSeconds_IsRead(string header, int seconds)
    {
        using var response = Response(HttpStatusCode.TooManyRequests, ("Retry-After", header));

        ModelRetryAdvice.Read(response).RetryAfter.ShouldBe(TimeSpan.FromSeconds(seconds));
    }

    [Fact]
    public void ARetryAfterAsADate_IsReadAsTheTimeLeftUntilIt_AndADateInThePastAsNoWait()
    {
        using var future = Response(HttpStatusCode.TooManyRequests, ("Retry-After", DateTimeOffset.UtcNow.AddSeconds(40).ToString("R")));
        using var past = Response(HttpStatusCode.TooManyRequests, ("Retry-After", DateTimeOffset.UtcNow.AddSeconds(-40).ToString("R")));

        ModelRetryAdvice.Read(future).RetryAfter!.Value.TotalSeconds.ShouldBeInRange(35, 41);
        ModelRetryAdvice.Read(past).RetryAfter.ShouldBe(TimeSpan.Zero);
    }

    [Theory]
    [InlineData("true", true)]
    [InlineData("FALSE", false)]
    public void XShouldRetry_IsRead(string header, bool expected)
    {
        using var response = Response(HttpStatusCode.BadGateway, ("x-should-retry", header));

        ModelRetryAdvice.Read(response).ShouldRetry.ShouldBe(expected);
    }

    [Fact]
    public void AResponseThatAdvisesNothing_HasNoAdvice_AndANonsenseHeaderIsIgnored()
    {
        using var plain = Response(HttpStatusCode.BadGateway);
        using var nonsense = Response(HttpStatusCode.BadGateway, ("Retry-After", "soon"), ("x-should-retry", "maybe"));

        ModelRetryAdvice.Read(plain).ShouldBeNull();
        ModelRetryAdvice.Read(nonsense).ShouldBeNull();
    }

    [Fact]
    public void TheAdviceOfTheResponse_TravelsOnTheFailureTheStatusBecomes()
    {
        using var response = Response(HttpStatusCode.TooManyRequests, ("Retry-After", "9"), ("x-should-retry", "true"));

        var failure = Should.Throw<ModelRateLimitedException>(() => ModelHttp.EnsureSuccess(response));

        failure.RetryAdvice.ShouldBe(new ModelRetryAdvice(TimeSpan.FromSeconds(9), true));
    }

    [Theory]
    [InlineData(408, typeof(ModelResponseInvalidException))]
    [InlineData(409, typeof(ModelResponseInvalidException))]
    [InlineData(529, typeof(ModelServerErrorException))]
    public void TheStatusesThatAreRetried_MapToTheFailuresTheRetryRulesKnow(int status, Type type)
    {
        var failure = Should.Throw<ModelCallException>(() => ModelHttp.EnsureSuccess(status));

        failure.ShouldBeOfType(type);
        AssistantModelRetry.IsRetryable(failure).ShouldBeTrue();
    }

    private static HttpResponseMessage Response(HttpStatusCode status, params (string Name, string Value)[] headers)
    {
        var response = new HttpResponseMessage(status);

        foreach (var (name, value) in headers) response.Headers.TryAddWithoutValidation(name, value);

        return response;
    }
}
