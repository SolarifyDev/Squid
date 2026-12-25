using Microsoft.Extensions.Time.Testing;
using Squid.Core.Services.Assistant.Runners;
using Squid.Core.Services.Assistant.Runners.Exceptions;

namespace Squid.UnitTests.Services.Assistant.Runners;

public class AssistantRunnerPairingLimiterTests
{
    private readonly FakeTimeProvider _time = new(DateTimeOffset.Parse("2026-12-16T10:00:00Z"));

    private AssistantRunnerPairingLimiter Limiter() => new(_time);

    private static void Fail(AssistantRunnerPairingLimiter limiter, string address, int times)
    {
        for (var i = 0; i < times; i++) limiter.RecordFailure(address);
    }

    [Fact]
    public void FewWrongCodes_AreNeverInTheWay()
    {
        var limiter = Limiter();

        Fail(limiter, "1.1.1.1", AssistantRunnerLimits.PairingFailuresPerAddress - 1);

        Should.NotThrow(() => limiter.EnsureAllowed("1.1.1.1"));
    }

    // Behind an ingress everybody shares one address: a few typos by one person must not lock everyone out for ten minutes.
    [Fact]
    public void TheAddressLimit_IsTwenty_BecauseEveryoneSharesOneAddressBehindAProxy_AndTheOverallLimitIsTheRealGuard()
    {
        AssistantRunnerLimits.PairingFailuresPerAddress.ShouldBe(20);
        AssistantRunnerLimits.PairingFailuresOverall.ShouldBe(60);

        var limiter = Limiter();

        Fail(limiter, "10.0.0.1", 6);

        Should.NotThrow(() => limiter.EnsureAllowed("10.0.0.1"));
    }

    [Fact]
    public void AnAddressThatFailedTooOften_IsRefused_AndAnotherIsNot()
    {
        var limiter = Limiter();

        Fail(limiter, "1.1.1.1", AssistantRunnerLimits.PairingFailuresPerAddress);

        Should.Throw<RunnerPairingRateLimitedException>(() => limiter.EnsureAllowed("1.1.1.1"));
        Should.NotThrow(() => limiter.EnsureAllowed("2.2.2.2"));
    }

    [Fact]
    public void EveryAddressTogether_AreLimitedToo_SoManyAddressesDoNotMultiplyTheGuesses()
    {
        var limiter = Limiter();

        for (var i = 0; i < AssistantRunnerLimits.PairingFailuresOverall; i++) limiter.RecordFailure($"10.0.0.{i}");

        Should.Throw<RunnerPairingRateLimitedException>(() => limiter.EnsureAllowed("203.0.113.9"));
    }

    [Fact]
    public void TheAllowance_ComesBackWhenTheWindowHasPassed()
    {
        var limiter = Limiter();

        Fail(limiter, "1.1.1.1", AssistantRunnerLimits.PairingFailuresPerAddress);
        _time.Advance(AssistantRunnerLimits.PairingWindow + TimeSpan.FromSeconds(1));

        Should.NotThrow(() => limiter.EnsureAllowed("1.1.1.1"));
    }

    [Fact]
    public void ASlidingWindow_OnlyCountsFailuresInsideIt()
    {
        var limiter = Limiter();

        Fail(limiter, "1.1.1.1", AssistantRunnerLimits.PairingFailuresPerAddress - 1);
        _time.Advance(AssistantRunnerLimits.PairingWindow - TimeSpan.FromSeconds(1));
        limiter.RecordFailure("1.1.1.1");

        Should.Throw<RunnerPairingRateLimitedException>(() => limiter.EnsureAllowed("1.1.1.1"));

        _time.Advance(TimeSpan.FromSeconds(2));

        Should.NotThrow(() => limiter.EnsureAllowed("1.1.1.1"), "the older failures slid out");
    }

    [Fact]
    public void ARequestWithNoAddress_IsLimitedAsOne()
    {
        var limiter = Limiter();

        Fail(limiter, null, AssistantRunnerLimits.PairingFailuresPerAddress);

        Should.Throw<RunnerPairingRateLimitedException>(() => limiter.EnsureAllowed(null));
    }
}
