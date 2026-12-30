using Microsoft.Extensions.Configuration;
using Squid.Core.Settings.Authentication;

namespace Squid.UnitTests.Services.Authentication.TwoFactor;

public sealed class TwoFactorAuthenticationSettingTests
{
    [Fact]
    public void EmptyConfiguration_UsesExpectedDefaults()
    {
        var config = new ConfigurationBuilder().Build();
        var setting = new TwoFactorAuthenticationSetting(config);

        setting.Issuer.ShouldBe(TwoFactorAuthenticationSetting.DefaultIssuer);
        setting.ChallengeLifetimeSeconds.ShouldBe(TwoFactorAuthenticationSetting.DefaultChallengeLifetimeSeconds);
        setting.MaxChallengeAttempts.ShouldBe(TwoFactorAuthenticationSetting.DefaultMaxChallengeAttempts);
        setting.RecoveryCodeCount.ShouldBe(TwoFactorAuthenticationSetting.DefaultRecoveryCodeCount);
        setting.RateLimitWindowSeconds.ShouldBe(TwoFactorAuthenticationSetting.DefaultRateLimitWindowSeconds);
        setting.RateLimitMaxAccountAttempts.ShouldBe(TwoFactorAuthenticationSetting.DefaultRateLimitMaxAccountAttempts);
        setting.RateLimitMaxIpAttempts.ShouldBe(TwoFactorAuthenticationSetting.DefaultRateLimitMaxIpAttempts);
        setting.RateLimitBlockSeconds.ShouldBe(TwoFactorAuthenticationSetting.DefaultRateLimitBlockSeconds);
        setting.TrustedProxies.ShouldBeEmpty();
    }

    [Fact]
    public void ValidCustomConfiguration_BindsAndTrimsAllSettings()
    {
        var config = BuildConfiguration(new Dictionary<string, string>
        {
            ["Authentication:TwoFactor:Issuer"] = "  Squid Prod  ",
            ["Authentication:TwoFactor:ChallengeLifetimeSeconds"] = "600",
            ["Authentication:TwoFactor:MaxChallengeAttempts"] = "8",
            ["Authentication:TwoFactor:RecoveryCodeCount"] = "12",
            ["Authentication:TwoFactor:RateLimit:WindowSeconds"] = "900",
            ["Authentication:TwoFactor:RateLimit:MaxAccountAttempts"] = "15",
            ["Authentication:TwoFactor:RateLimit:MaxIpAttempts"] = "60",
            ["Authentication:TwoFactor:RateLimit:BlockSeconds"] = "1200",
            ["Authentication:TwoFactor:TrustedProxies:0"] = " 10.0.0.0/8 ",
            ["Authentication:TwoFactor:TrustedProxies:1"] = "   ",
            ["Authentication:TwoFactor:TrustedProxies:2"] = "127.0.0.1"
        });

        var setting = new TwoFactorAuthenticationSetting(config);

        setting.Issuer.ShouldBe("Squid Prod");
        setting.ChallengeLifetimeSeconds.ShouldBe(600);
        setting.MaxChallengeAttempts.ShouldBe(8);
        setting.RecoveryCodeCount.ShouldBe(12);
        setting.RateLimitWindowSeconds.ShouldBe(900);
        setting.RateLimitMaxAccountAttempts.ShouldBe(15);
        setting.RateLimitMaxIpAttempts.ShouldBe(60);
        setting.RateLimitBlockSeconds.ShouldBe(1200);
        setting.TrustedProxies.ShouldBe(new[] { "10.0.0.0/8", "127.0.0.1" });
    }

    [Fact]
    public void ExactBoundaryValues_AreAccepted()
    {
        var minConfig = BuildConfiguration(new Dictionary<string, string>
        {
            ["Authentication:TwoFactor:Issuer"] = "S",
            ["Authentication:TwoFactor:ChallengeLifetimeSeconds"] = TwoFactorAuthenticationSetting.MinChallengeLifetimeSeconds.ToString(),
            ["Authentication:TwoFactor:MaxChallengeAttempts"] = TwoFactorAuthenticationSetting.MinMaxChallengeAttempts.ToString(),
            ["Authentication:TwoFactor:RecoveryCodeCount"] = TwoFactorAuthenticationSetting.MinRecoveryCodeCount.ToString(),
            ["Authentication:TwoFactor:RateLimit:WindowSeconds"] = TwoFactorAuthenticationSetting.MinRateLimitWindowSeconds.ToString(),
            ["Authentication:TwoFactor:RateLimit:MaxAccountAttempts"] = TwoFactorAuthenticationSetting.MinRateLimitMaxAccountAttempts.ToString(),
            ["Authentication:TwoFactor:RateLimit:MaxIpAttempts"] = TwoFactorAuthenticationSetting.MinRateLimitMaxIpAttempts.ToString(),
            ["Authentication:TwoFactor:RateLimit:BlockSeconds"] = TwoFactorAuthenticationSetting.MinRateLimitBlockSeconds.ToString()
        });

        var maxConfig = BuildConfiguration(new Dictionary<string, string>
        {
            ["Authentication:TwoFactor:Issuer"] = new string('A', TwoFactorAuthenticationSetting.MaxIssuerLength),
            ["Authentication:TwoFactor:ChallengeLifetimeSeconds"] = TwoFactorAuthenticationSetting.MaxChallengeLifetimeSeconds.ToString(),
            ["Authentication:TwoFactor:MaxChallengeAttempts"] = TwoFactorAuthenticationSetting.MaxMaxChallengeAttempts.ToString(),
            ["Authentication:TwoFactor:RecoveryCodeCount"] = TwoFactorAuthenticationSetting.MaxRecoveryCodeCount.ToString(),
            ["Authentication:TwoFactor:RateLimit:WindowSeconds"] = TwoFactorAuthenticationSetting.MaxRateLimitWindowSeconds.ToString(),
            ["Authentication:TwoFactor:RateLimit:MaxAccountAttempts"] = TwoFactorAuthenticationSetting.MaxRateLimitMaxAccountAttempts.ToString(),
            ["Authentication:TwoFactor:RateLimit:MaxIpAttempts"] = TwoFactorAuthenticationSetting.MaxRateLimitMaxIpAttempts.ToString(),
            ["Authentication:TwoFactor:RateLimit:BlockSeconds"] = TwoFactorAuthenticationSetting.MaxRateLimitBlockSeconds.ToString()
        });

        Should.NotThrow(() => new TwoFactorAuthenticationSetting(minConfig));
        Should.NotThrow(() => new TwoFactorAuthenticationSetting(maxConfig));
    }

    [Theory]
    [InlineData("Authentication:TwoFactor:Issuer", "Squid:Prod")]
    [InlineData("Authentication:TwoFactor:ChallengeLifetimeSeconds", "59")]
    [InlineData("Authentication:TwoFactor:ChallengeLifetimeSeconds", "901")]
    [InlineData("Authentication:TwoFactor:MaxChallengeAttempts", "2")]
    [InlineData("Authentication:TwoFactor:MaxChallengeAttempts", "11")]
    [InlineData("Authentication:TwoFactor:RecoveryCodeCount", "5")]
    [InlineData("Authentication:TwoFactor:RecoveryCodeCount", "21")]
    [InlineData("Authentication:TwoFactor:RateLimit:WindowSeconds", "59")]
    [InlineData("Authentication:TwoFactor:RateLimit:WindowSeconds", "3601")]
    [InlineData("Authentication:TwoFactor:RateLimit:MaxAccountAttempts", "2")]
    [InlineData("Authentication:TwoFactor:RateLimit:MaxAccountAttempts", "31")]
    [InlineData("Authentication:TwoFactor:RateLimit:MaxIpAttempts", "4")]
    [InlineData("Authentication:TwoFactor:RateLimit:MaxIpAttempts", "121")]
    [InlineData("Authentication:TwoFactor:RateLimit:BlockSeconds", "59")]
    [InlineData("Authentication:TwoFactor:RateLimit:BlockSeconds", "3601")]
    public void OutOfRangeOrInvalidSetting_ThrowsInvalidOperationException(string key, string value)
    {
        var config = BuildConfiguration(new Dictionary<string, string>
        {
            [key] = value
        });

        Should.Throw<InvalidOperationException>(() => new TwoFactorAuthenticationSetting(config));
    }

    [Fact]
    public void IssuerExceedingMaxLength_ThrowsInvalidOperationException()
    {
        var config = BuildConfiguration(new Dictionary<string, string>
        {
            ["Authentication:TwoFactor:Issuer"] = new string('X', TwoFactorAuthenticationSetting.MaxIssuerLength + 1)
        });

        Should.Throw<InvalidOperationException>(() => new TwoFactorAuthenticationSetting(config));
    }

    [Fact]
    public void StartupCheck_FailsFastOnInvalidConfiguration_AndPassesOnDefaults()
    {
        Should.NotThrow(() => new Squid.Core.Services.Authentication.TwoFactor.TwoFactorAuthenticationStartupCheck(new TwoFactorAuthenticationSetting()).Start());

        var invalid = new TwoFactorAuthenticationSetting { ChallengeLifetimeSeconds = 1 };
        Should.Throw<InvalidOperationException>(() => new Squid.Core.Services.Authentication.TwoFactor.TwoFactorAuthenticationStartupCheck(invalid).Start());
    }

    private static IConfiguration BuildConfiguration(Dictionary<string, string> values)
    {
        return new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();
    }
}
