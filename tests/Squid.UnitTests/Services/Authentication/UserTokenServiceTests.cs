using System.Globalization;
using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.Authentication.TwoFactor;
using Squid.Message.Constants;

namespace Squid.UnitTests.Services.Authentication;

public sealed class UserTokenServiceTests
{
    private const string TestSigningKey = "unit-test-jwt-signing-key-0123456789-abcdef";

    [Fact]
    public void GenerateToken_PasswordOnlySession_IncludesAuthVersionAmrPwdAndAuthTime_AndNeverIncludesMfa()
    {
        var fixedNow = new DateTimeOffset(2026, 6, 15, 10, 30, 45, TimeSpan.Zero);
        var service = new UserTokenService(CreateConfiguration(), new FixedTimeProvider(fixedNow));
        var user = CreateUser(id: 42, userName: "alice", authVersion: 7);

        var (accessToken, expiresAtUtc) = service.GenerateToken(user);

        expiresAtUtc.ShouldBe(fixedNow.UtcDateTime.AddHours(24));

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(accessToken);

        jwt.Claims.Single(c => c.Type == JwtRegisteredClaimNames.Jti).Value.ShouldNotBeNullOrWhiteSpace();
        jwt.Claims.Single(c => c.Type == SquidClaimTypes.SignInVersion).Value.ShouldBe("7");
        jwt.Claims.Single(c => c.Type == SquidClaimTypes.AuthTime).Value.ShouldBe(fixedNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));

        var amrValues = jwt.Claims.Where(c => c.Type == SquidClaimTypes.AuthMethod).Select(c => c.Value).ToList();
        amrValues.ShouldBe([AuthMethodValues.Password]);
        amrValues.ShouldNotContain(AuthMethodValues.Mfa);
        amrValues.ShouldNotContain(AuthMethodValues.Totp);

        jwt.Claims.ShouldNotContain(c => c.Type == SquidClaimTypes.MfaFactor);
        jwt.Claims.ShouldNotContain(c => c.Type == SquidClaimTypes.MfaPolicyVersion);
    }

    [Fact]
    public void GenerateToken_SingleArgConstructor_ProducesValidSignedToken()
    {
        var service = new UserTokenService(CreateConfiguration());
        var user = CreateUser(id: 11, userName: "bob", authVersion: 2);

        var (accessToken, expiresAtUtc) = service.GenerateToken(user);

        expiresAtUtc.ShouldBeGreaterThan(DateTime.UtcNow);

        var principal = ValidateJwt(accessToken, validateLifetime: true);
        principal.FindFirst(ClaimTypes.NameIdentifier)?.Value.ShouldBe("11");
        principal.FindFirst(ClaimTypes.Name)?.Value.ShouldBe("bob");
        principal.FindFirst(SquidClaimTypes.SignInVersion)?.Value.ShouldBe("2");
    }

    [Fact]
    public void GenerateToken_NullUserAccount_ThrowsArgumentNullException()
    {
        var service = new UserTokenService(CreateConfiguration());

        Should.Throw<ArgumentNullException>(() => service.GenerateToken(null));
    }

    [Fact]
    public void GenerateMfaToken_ValidVerifiedSession_IncludesAuthVersionMfaAmrFactorPolicyVersionAndAuthTime()
    {
        var fixedNow = new DateTimeOffset(2026, 6, 15, 10, 30, 45, TimeSpan.Zero);
        var authenticatedAt = new DateTimeOffset(2026, 6, 15, 10, 30, 40, TimeSpan.Zero);
        var service = new UserTokenService(CreateConfiguration(expiryHours: 12), new FixedTimeProvider(fixedNow));
        var user = CreateUser(id: 99, userName: "carol", authVersion: 4);
        var verifiedMfa = new VerifiedMfaSession(MfaFactorTypes.Totp, authenticatedAt, PolicyVersion: 3);

        var (accessToken, expiresAtUtc) = service.GenerateMfaToken(user, verifiedMfa);

        expiresAtUtc.ShouldBe(fixedNow.UtcDateTime.AddHours(12));

        var jwt = new JwtSecurityTokenHandler().ReadJwtToken(accessToken);

        jwt.Claims.Single(c => c.Type == JwtRegisteredClaimNames.Jti).Value.ShouldNotBeNullOrWhiteSpace();
        jwt.Claims.Single(c => c.Type == SquidClaimTypes.SignInVersion).Value.ShouldBe("4");
        jwt.Claims.Single(c => c.Type == SquidClaimTypes.MfaFactor).Value.ShouldBe(MfaFactorTypes.Totp);
        jwt.Claims.Single(c => c.Type == SquidClaimTypes.MfaPolicyVersion).Value.ShouldBe("3");
        jwt.Claims.Single(c => c.Type == SquidClaimTypes.AuthTime).Value.ShouldBe(authenticatedAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture));

        var amrValues = jwt.Claims.Where(c => c.Type == SquidClaimTypes.AuthMethod).Select(c => c.Value).ToList();
        amrValues.ShouldBe([AuthMethodValues.Password, AuthMethodValues.Mfa, MfaFactorTypes.Totp], ignoreOrder: true);

        var principal = ValidateJwt(accessToken, validateLifetime: false);
        principal.FindFirst(ClaimTypes.NameIdentifier)?.Value.ShouldBe("99");
        principal.FindFirst(ClaimTypes.Name)?.Value.ShouldBe("carol");
        principal.FindFirst(SquidClaimTypes.MfaFactor)?.Value.ShouldBe(MfaFactorTypes.Totp);
        principal.FindFirst(SquidClaimTypes.MfaPolicyVersion)?.Value.ShouldBe("3");
    }

    [Fact]
    public void GenerateMfaToken_NullVerifiedSession_ThrowsArgumentNullException()
    {
        var service = new UserTokenService(CreateConfiguration());
        var user = CreateUser(id: 1, userName: "admin", authVersion: 0);

        Should.Throw<ArgumentNullException>(() => service.GenerateMfaToken(user, null));
    }

    [Fact]
    public void GenerateMfaToken_NullUserAccount_ThrowsArgumentNullException()
    {
        var service = new UserTokenService(CreateConfiguration());
        var verifiedMfa = new VerifiedMfaSession(MfaFactorTypes.Totp, DateTimeOffset.UtcNow, PolicyVersion: 1);

        Should.Throw<ArgumentNullException>(() => service.GenerateMfaToken(null, verifiedMfa));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void GenerateMfaToken_MissingFactorType_ThrowsArgumentException(string factorType)
    {
        var service = new UserTokenService(CreateConfiguration());
        var user = CreateUser(id: 1, userName: "admin", authVersion: 0);
        var verifiedMfa = new VerifiedMfaSession(factorType, DateTimeOffset.UtcNow, PolicyVersion: 1);

        Should.Throw<ArgumentException>(() => service.GenerateMfaToken(user, verifiedMfa));
    }

    private static IConfiguration CreateConfiguration(double? expiryHours = null)
    {
        var values = new Dictionary<string, string>
        {
            ["Authentication:Jwt:SymmetricKey"] = TestSigningKey
        };

        if (expiryHours.HasValue)
            values["Authentication:Jwt:UserTokenExpiryHours"] = expiryHours.Value.ToString(CultureInfo.InvariantCulture);

        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static UserAccount CreateUser(int id, string userName, long authVersion) => new()
    {
        Id = id,
        UserName = userName,
        DisplayName = userName,
        IsSystem = false,
        SignInVersion = (int)authVersion
    };

    private static ClaimsPrincipal ValidateJwt(string token, bool validateLifetime)
    {
        var parameters = new TokenValidationParameters
        {
            ValidateIssuer = false,
            ValidateAudience = false,
            ValidateLifetime = validateLifetime,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestSigningKey.PadRight(256 / 8, '\0')))
        };

        return new JwtSecurityTokenHandler().ValidateToken(token, parameters, out _);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
