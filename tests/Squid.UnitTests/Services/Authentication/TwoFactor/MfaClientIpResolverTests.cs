using System.Net;
using Microsoft.AspNetCore.Http;
using Squid.Core.Services.Authentication.TwoFactor;
using Squid.Core.Settings.Authentication;

namespace Squid.UnitTests.Services.Authentication.TwoFactor;

public sealed class MfaClientIpResolverTests
{
    [Fact]
    public void ResolveClientIp_ReturnsNullWhenNoHttpContext()
    {
        var setting = new TwoFactorAuthenticationSetting();

        new MfaClientIpResolver(setting, httpContextAccessor: null).ResolveClientIp().ShouldBeNull();

        var emptyAccessor = new HttpContextAccessor { HttpContext = null };
        new MfaClientIpResolver(setting, emptyAccessor).ResolveClientIp().ShouldBeNull();
    }

    [Fact]
    public void ResolveClientIp_IgnoresSpoofedForwardedForWhenNoTrustedProxiesConfigured()
    {
        var setting = new TwoFactorAuthenticationSetting();
        var resolver = CreateResolver(setting, "198.51.100.77", "203.0.113.10");

        resolver.ResolveClientIp().ShouldBe("198.51.100.77");
        // Repeated requests still fall back cleanly to the proxy IP after the one-time warning has fired.
        resolver.ResolveClientIp().ShouldBe("198.51.100.77");
    }

    [Fact]
    public void ResolveClientIp_IgnoresSpoofedForwardedForWhenRemoteIpIsNotTrusted()
    {
        var setting = new TwoFactorAuthenticationSetting
        {
            TrustedProxies = ["10.0.0.0/8", "127.0.0.1"]
        };

        var resolver = CreateResolver(setting, "198.51.100.77", "203.0.113.10");

        resolver.ResolveClientIp().ShouldBe("198.51.100.77");
    }

    [Fact]
    public void ResolveClientIp_ResolvesForwardedClientIpWhenRemoteMatchesExactTrustedProxy()
    {
        var setting = new TwoFactorAuthenticationSetting
        {
            TrustedProxies = ["127.0.0.1"]
        };

        var resolver = CreateResolver(setting, "127.0.0.1", "203.0.113.45");

        resolver.ResolveClientIp().ShouldBe("203.0.113.45");
    }

    [Fact]
    public void ResolveClientIp_WalksRightToLeftAcrossTrustedCidrChainAndIgnoresSpoofedLeftmostEntry()
    {
        var setting = new TwoFactorAuthenticationSetting
        {
            TrustedProxies = ["10.0.0.0/8", "172.16.0.0/12"]
        };

        // Client spoofed 198.51.100.1; edge proxy saw real client 203.0.113.50 and forwarded through 172.16.1.9 -> 10.0.0.4.
        var resolver = CreateResolver(setting, "10.0.0.4", "198.51.100.1, 203.0.113.50, 172.16.1.9");

        resolver.ResolveClientIp().ShouldBe("203.0.113.50");
    }

    [Fact]
    public void ResolveClientIp_FallsBackToRemoteIpWhenAllForwardedEntriesAreTrustedOrInvalid()
    {
        var setting = new TwoFactorAuthenticationSetting
        {
            TrustedProxies = ["10.0.0.0/8"]
        };

        var allTrusted = CreateResolver(setting, "10.0.0.4", "10.0.0.1, 10.0.0.2");
        allTrusted.ResolveClientIp().ShouldBe("10.0.0.4");

        var malformedRight = CreateResolver(setting, "10.0.0.4", "203.0.113.50, not-an-ip, 10.0.0.2");
        malformedRight.ResolveClientIp().ShouldBe("10.0.0.4");
    }

    [Fact]
    public void ResolveClientIp_NormalizesIpv4MappedIpv6Addresses()
    {
        var setting = new TwoFactorAuthenticationSetting
        {
            TrustedProxies = ["10.0.0.0/8"]
        };

        var mappedRemoteProxy = CreateResolver(setting, "::ffff:10.0.0.5", "::ffff:203.0.113.88");
        mappedRemoteProxy.ResolveClientIp().ShouldBe("203.0.113.88");

        var mappedUntrusted = CreateResolver(new TwoFactorAuthenticationSetting(), "::ffff:198.51.100.12", "203.0.113.88");
        mappedUntrusted.ResolveClientIp().ShouldBe("198.51.100.12");
    }

    [Fact]
    public void ResolveClientIp_StripsPortsFromIpv4AndBracketedIpv6ForwardedEntries()
    {
        var setting = new TwoFactorAuthenticationSetting
        {
            TrustedProxies = ["10.0.0.0/8"]
        };

        var ipv4WithPort = CreateResolver(setting, "10.0.0.4", "203.0.113.50:54321, 10.0.0.2:443");
        ipv4WithPort.ResolveClientIp().ShouldBe("203.0.113.50");

        var ipv6WithPort = CreateResolver(setting, "10.0.0.4", "[2001:db8:1:2::99]:54321");
        ipv6WithPort.ResolveClientIp().ShouldBe("2001:db8:1:2::99");
    }

    [Fact]
    public void RateLimiter_NormalizeIpSubject_BucketsIpv6ToSlash64AndKeepsIpv4Exact()
    {
        MfaRateLimiter.NormalizeIpSubject("2001:db8:1:2::1").ShouldBe("2001:db8:1:2::/64");
        MfaRateLimiter.NormalizeIpSubject("2001:db8:1:2:ffff:ffff:ffff:ffff").ShouldBe("2001:db8:1:2::/64");
        MfaRateLimiter.NormalizeIpSubject("::ffff:203.0.113.10").ShouldBe("203.0.113.10");
        MfaRateLimiter.NormalizeIpSubject("203.0.113.10").ShouldBe("203.0.113.10");
    }

    [Fact]
    public void RateLimitKeyProvider_MissingJwtKey_FailsClosedOnGetKey()
    {
        var provider = new MfaRateLimitKeyProvider(configuration: null);

        Should.Throw<InvalidOperationException>(() => provider.GetKey());
    }

    private static MfaClientIpResolver CreateResolver(
        TwoFactorAuthenticationSetting setting,
        string remoteIp,
        string forwardedFor = null)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(remoteIp);

        if (forwardedFor != null)
            context.Request.Headers["X-Forwarded-For"] = forwardedFor;

        var accessor = new HttpContextAccessor { HttpContext = context };
        return new MfaClientIpResolver(setting, accessor);
    }
}
