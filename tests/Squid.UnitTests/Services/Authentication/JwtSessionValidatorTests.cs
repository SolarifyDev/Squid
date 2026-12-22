using System.IdentityModel.Tokens.Jwt;
using System.Linq;
using System.Linq.Expressions;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.IdentityModel.Tokens;
using MockQueryable;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.Authentication.TwoFactor;
using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Core.Settings.Authentication;
using Squid.Message.Constants;

namespace Squid.UnitTests.Services.Authentication;

public sealed class JwtSessionValidatorTests
{
    private const string TestSigningKey = "unit-test-validator-jwt-key-0123456789-abcdef";

    [Fact]
    public async Task ValidateAsync_PasswordToken_WhenPolicyOff_ReturnsValid()
    {
        var user = CreateUser(id: 1, authVersion: 2);
        var validator = BuildValidator([user], [new AuthenticationSettings { RequireTwoFactor = false, TwoFactorPolicyVersion = 0 }]);
        var principal = CreatePrincipal(userId: "1", authVersion: "2", authMethods: [AuthMethodValues.Password]);

        var result = await validator.ValidateAsync(principal);

        result.IsValid.ShouldBeTrue();
        result.ErrorKind.ShouldBeNull();
    }

    [Fact]
    public async Task ValidateAsync_PasswordToken_WhenSettingsRowMissing_ReturnsValid()
    {
        var user = CreateUser(id: 1, authVersion: 0);
        var validator = BuildValidator([user], settings: []);
        var principal = CreatePrincipal(userId: "1", authVersion: "0", authMethods: [AuthMethodValues.Password]);

        var result = await validator.ValidateAsync(principal);

        result.IsValid.ShouldBeTrue();
    }

    [Fact]
    public async Task ValidateAsync_PasswordToken_WhenPolicyOn_RejectsWithTwoFactorRequired()
    {
        var user = CreateUser(id: 1, authVersion: 0);
        var validator = BuildValidator(
            [user],
            [new AuthenticationSettings { RequireTwoFactor = true, TwoFactorPolicyVersion = 1 }],
            [new UserAccountMfa { UserAccountId = 1, EnabledAt = DateTimeOffset.UtcNow }]);
        var principal = CreatePrincipal(userId: "1", authVersion: "0", authMethods: [AuthMethodValues.Password]);

        var result = await validator.ValidateAsync(principal);

        result.IsValid.ShouldBeFalse();
        result.ErrorKind.ShouldBe(TwoFactorRequiredException.ErrorKind);
    }

    [Fact]
    public async Task ValidateAsync_MfaToken_WhenPolicyOnAndEnrolled_ReturnsValid()
    {
        var user = CreateUser(id: 7, authVersion: 3);
        var validator = BuildValidator(
            [user],
            [new AuthenticationSettings { RequireTwoFactor = true, TwoFactorPolicyVersion = 2 }],
            [new UserAccountMfa { UserAccountId = 7, EnabledAt = DateTimeOffset.UtcNow }]);
        var principal = CreatePrincipal(
            userId: "7",
            authVersion: "3",
            authMethods: [AuthMethodValues.Password, AuthMethodValues.Mfa, AuthMethodValues.Totp],
            mfaPolicyVersion: "2");

        var result = await validator.ValidateAsync(principal);

        result.IsValid.ShouldBeTrue();
    }

    [Fact]
    public async Task ValidateAsync_RealIssuedMfaJwt_WithDefaultInboundClaimMapping_WhenPolicyOnAndEnrolled_ReturnsValid()
    {
        var user = CreateUser(id: 15, authVersion: 1);
        var validator = BuildValidator(
            [user],
            [new AuthenticationSettings { RequireTwoFactor = true, TwoFactorPolicyVersion = 4 }],
            [new UserAccountMfa { UserAccountId = 15, EnabledAt = DateTimeOffset.UtcNow }],
            new TwoFactorAuthenticationSetting { EnforcePolicyVersionOnSession = true });

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = TestSigningKey })
            .Build();
        var tokenService = new UserTokenService(config);
        var (jwt, _) = tokenService.GenerateMfaToken(user, new VerifiedMfaSession(MfaFactorTypes.Totp, DateTimeOffset.UtcNow, PolicyVersion: 4));

        var validationParameters = new TokenValidationParameters
        {
            ValidateIssuer = false,
            ValidateAudience = false,
            ValidateLifetime = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(TestSigningKey.PadRight(256 / 8, '\0')))
        };

        // Default MapInboundClaims=true maps JWT "amr" -> "http://schemas.microsoft.com/claims/authnmethodsreferences".
        var principal = new JwtSecurityTokenHandler().ValidateToken(jwt, validationParameters, out _);

        var result = await validator.ValidateAsync(principal);

        result.IsValid.ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ValidateAsync_MfaToken_WhenUserMfaNotEnabledOrReset_RejectsWithTwoFactorRequired(bool hasPendingOnlyRow)
    {
        var user = CreateUser(id: 7, authVersion: 3);
        var mfaRows = hasPendingOnlyRow
            ? new List<UserAccountMfa> { new() { UserAccountId = 7, EnabledAt = null, PendingSecretCiphertext = "SQUID_ENCRYPTED_V3:pending" } }
            : new List<UserAccountMfa>();
        var validator = BuildValidator(
            [user],
            [new AuthenticationSettings { RequireTwoFactor = true, TwoFactorPolicyVersion = 1 }],
            mfaRows);
        var principal = CreatePrincipal(
            userId: "7",
            authVersion: "3",
            authMethods: [AuthMethodValues.Password, AuthMethodValues.Mfa, AuthMethodValues.Totp],
            mfaPolicyVersion: "1");

        var result = await validator.ValidateAsync(principal);

        result.IsValid.ShouldBeFalse();
        result.ErrorKind.ShouldBe(TwoFactorRequiredException.ErrorKind);
    }

    [Fact]
    public async Task ValidateAsync_AuthVersionMismatch_RejectsWithSessionRevoked()
    {
        var user = CreateUser(id: 1, authVersion: 5);
        var validator = BuildValidator([user], [new AuthenticationSettings { RequireTwoFactor = false }]);
        var principal = CreatePrincipal(userId: "1", authVersion: "4", authMethods: [AuthMethodValues.Password]);

        var result = await validator.ValidateAsync(principal);

        result.IsValid.ShouldBeFalse();
        result.ErrorKind.ShouldBe(SessionRevokedException.ErrorKind);
    }

    [Fact]
    public async Task ValidateAsync_InvalidAuthVersionClaim_RejectsWithSessionRevoked()
    {
        var user = CreateUser(id: 1, authVersion: 0);
        var validator = BuildValidator([user], [new AuthenticationSettings { RequireTwoFactor = false }]);
        var principal = CreatePrincipal(userId: "1", authVersion: "not-a-number", authMethods: [AuthMethodValues.Password]);

        var result = await validator.ValidateAsync(principal);

        result.IsValid.ShouldBeFalse();
        result.ErrorKind.ShouldBe(SessionRevokedException.ErrorKind);
    }

    [Fact]
    public async Task ValidateAsync_DisabledUser_RejectsWithSessionRevoked()
    {
        var user = CreateUser(id: 1, authVersion: 0, isDisabled: true);
        var validator = BuildValidator([user], [new AuthenticationSettings { RequireTwoFactor = false }]);
        var principal = CreatePrincipal(userId: "1", authVersion: "0", authMethods: [AuthMethodValues.Password]);

        var result = await validator.ValidateAsync(principal);

        result.IsValid.ShouldBeFalse();
        result.ErrorKind.ShouldBe(SessionRevokedException.ErrorKind);
    }

    [Fact]
    public async Task ValidateAsync_ServiceAccountUser_RejectsWithSessionRevoked()
    {
        var user = CreateUser(id: 1, authVersion: 0, isService: true);
        var validator = BuildValidator([user], [new AuthenticationSettings { RequireTwoFactor = false }]);
        var principal = CreatePrincipal(userId: "1", authVersion: "0", authMethods: [AuthMethodValues.Password]);

        var result = await validator.ValidateAsync(principal);

        result.IsValid.ShouldBeFalse();
        result.ErrorKind.ShouldBe(SessionRevokedException.ErrorKind);
    }

    [Fact]
    public async Task ValidateAsync_UserNotFound_RejectsWithSessionRevoked()
    {
        var validator = BuildValidator(users: [], settings: []);
        var principal = CreatePrincipal(userId: "999", authVersion: "0", authMethods: [AuthMethodValues.Password]);

        var result = await validator.ValidateAsync(principal);

        result.IsValid.ShouldBeFalse();
        result.ErrorKind.ShouldBe(SessionRevokedException.ErrorKind);
    }

    [Fact]
    public async Task ValidateAsync_NullPrincipal_RejectsWithSessionRevoked()
    {
        var validator = BuildValidator([CreateUser(id: 1, authVersion: 0)], settings: []);

        var result = await validator.ValidateAsync(null);

        result.IsValid.ShouldBeFalse();
        result.ErrorKind.ShouldBe(SessionRevokedException.ErrorKind);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("-5")]
    public async Task ValidateAsync_MissingOrInvalidNameIdentifierClaim_RejectsWithSessionRevoked(string userIdClaim)
    {
        var validator = BuildValidator([CreateUser(id: 1, authVersion: 0)], settings: []);
        var principal = CreatePrincipal(userId: userIdClaim, authVersion: "0", authMethods: [AuthMethodValues.Password]);

        var result = await validator.ValidateAsync(principal);

        result.IsValid.ShouldBeFalse();
        result.ErrorKind.ShouldBe(SessionRevokedException.ErrorKind);
    }

    [Fact]
    public async Task ValidateAsync_EnforcePolicyVersionOnSessionFalse_AcceptsOlderPolicyVersionMfaToken()
    {
        var user = CreateUser(id: 3, authVersion: 1);
        var validator = BuildValidator(
            [user],
            [new AuthenticationSettings { RequireTwoFactor = true, TwoFactorPolicyVersion = 5 }],
            [new UserAccountMfa { UserAccountId = 3, EnabledAt = DateTimeOffset.UtcNow }],
            new TwoFactorAuthenticationSetting { EnforcePolicyVersionOnSession = false });
        var principal = CreatePrincipal(
            userId: "3",
            authVersion: "1",
            authMethods: [AuthMethodValues.Password, AuthMethodValues.Mfa, AuthMethodValues.Totp],
            mfaPolicyVersion: "1");

        var result = await validator.ValidateAsync(principal);

        result.IsValid.ShouldBeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("invalid")]
    [InlineData("4")]
    public async Task ValidateAsync_EnforcePolicyVersionOnSessionTrue_RejectsMissingOrOlderPolicyVersion(string tokenPolicyVersion)
    {
        var user = CreateUser(id: 3, authVersion: 1);
        var validator = BuildValidator(
            [user],
            [new AuthenticationSettings { RequireTwoFactor = true, TwoFactorPolicyVersion = 5 }],
            [new UserAccountMfa { UserAccountId = 3, EnabledAt = DateTimeOffset.UtcNow }],
            new TwoFactorAuthenticationSetting { EnforcePolicyVersionOnSession = true });
        var principal = CreatePrincipal(
            userId: "3",
            authVersion: "1",
            authMethods: [AuthMethodValues.Password, AuthMethodValues.Mfa, AuthMethodValues.Totp],
            mfaPolicyVersion: tokenPolicyVersion);

        var result = await validator.ValidateAsync(principal);

        result.IsValid.ShouldBeFalse();
        result.ErrorKind.ShouldBe(TwoFactorRequiredException.ErrorKind);
    }

    [Fact]
    public async Task ValidateAsync_EnforcePolicyVersionOnSessionTrue_AcceptsCurrentOrNewerPolicyVersion()
    {
        var user = CreateUser(id: 3, authVersion: 1);
        var validator = BuildValidator(
            [user],
            [new AuthenticationSettings { RequireTwoFactor = true, TwoFactorPolicyVersion = 5 }],
            [new UserAccountMfa { UserAccountId = 3, EnabledAt = DateTimeOffset.UtcNow }],
            new TwoFactorAuthenticationSetting { EnforcePolicyVersionOnSession = true });
        var principal = CreatePrincipal(
            userId: "3",
            authVersion: "1",
            authMethods: [AuthMethodValues.Password, AuthMethodValues.Mfa, AuthMethodValues.Totp],
            mfaPolicyVersion: "5");

        var result = await validator.ValidateAsync(principal);

        result.IsValid.ShouldBeTrue();
    }

    [Fact]
    public async Task ValidateAsync_PreUpgradeTokenWithoutAuthVersion_WhenPolicyOffAndAuthVersionZero_ReturnsValid()
    {
        var user = CreateUser(id: 1, authVersion: 0);
        var validator = BuildValidator([user], [new AuthenticationSettings { RequireTwoFactor = false }]);
        var principal = CreatePrincipal(userId: "1", authVersion: null, authMethods: []);

        var result = await validator.ValidateAsync(principal);

        result.IsValid.ShouldBeTrue();
    }

    [Fact]
    public async Task ValidateAsync_PreUpgradeTokenWithoutAuthVersion_WhenPolicyOffAndAuthVersionNonZero_RejectsWithSessionRevoked()
    {
        var user = CreateUser(id: 1, authVersion: 1);
        var validator = BuildValidator([user], [new AuthenticationSettings { RequireTwoFactor = false }]);
        var principal = CreatePrincipal(userId: "1", authVersion: null, authMethods: []);

        var result = await validator.ValidateAsync(principal);

        result.IsValid.ShouldBeFalse();
        result.ErrorKind.ShouldBe(SessionRevokedException.ErrorKind);
    }

    [Fact]
    public async Task ValidateAsync_PreUpgradeTokenWithoutAuthVersion_WhenPolicyOn_RejectsWithTwoFactorRequired()
    {
        var user = CreateUser(id: 1, authVersion: 0);
        var validator = BuildValidator(
            [user],
            [new AuthenticationSettings { RequireTwoFactor = true, TwoFactorPolicyVersion = 1 }],
            [new UserAccountMfa { UserAccountId = 1, EnabledAt = DateTimeOffset.UtcNow }]);
        var principal = CreatePrincipal(userId: "1", authVersion: null, authMethods: [AuthMethodValues.Mfa]);

        var result = await validator.ValidateAsync(principal);

        result.IsValid.ShouldBeFalse();
        result.ErrorKind.ShouldBe(TwoFactorRequiredException.ErrorKind);
    }

    private static JwtSessionValidator BuildValidator(
        List<UserAccount> users,
        List<AuthenticationSettings> settings,
        List<UserAccountMfa> mfaRows = null,
        TwoFactorAuthenticationSetting setting = null)
    {
        var mfaStore = mfaRows ?? [];
        var repository = new Mock<IRepository>();

        repository.Setup(r => r.QueryNoTracking<UserAccount>(It.IsAny<Expression<Func<UserAccount, bool>>>()))
            .Returns((Expression<Func<UserAccount, bool>> predicate) =>
            {
                var compiled = predicate?.Compile();
                var filtered = compiled == null ? users.ToList() : users.Where(compiled).ToList();
                return filtered.AsQueryable().BuildMock();
            });

        repository.Setup(r => r.QueryNoTracking<AuthenticationSettings>(It.IsAny<Expression<Func<AuthenticationSettings, bool>>>()))
            .Returns((Expression<Func<AuthenticationSettings, bool>> predicate) =>
            {
                var compiled = predicate?.Compile();
                var filtered = compiled == null ? settings.ToList() : settings.Where(compiled).ToList();
                return filtered.AsQueryable().BuildMock();
            });

        repository.Setup(r => r.AnyAsync(It.IsAny<Expression<Func<UserAccountMfa, bool>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Expression<Func<UserAccountMfa, bool>> predicate, CancellationToken _) =>
                mfaStore.Any(predicate.Compile()));

        return new JwtSessionValidator(repository.Object, setting ?? new TwoFactorAuthenticationSetting());
    }

    private static UserAccount CreateUser(int id, long authVersion, bool isDisabled = false, bool isService = false) => new()
    {
        Id = id,
        UserName = $"user-{id}",
        DisplayName = $"User {id}",
        SignInVersion = (int)authVersion,
        IsDisabled = isDisabled,
        IsService = isService
    };

    private static ClaimsPrincipal CreatePrincipal(
        string userId,
        string authVersion,
        IEnumerable<string> authMethods,
        string mfaPolicyVersion = null)
    {
        var claims = new List<Claim>();

        if (userId != null)
            claims.Add(new Claim(ClaimTypes.NameIdentifier, userId));

        if (authVersion != null)
            claims.Add(new Claim(SquidClaimTypes.SignInVersion, authVersion));

        foreach (var method in authMethods)
            claims.Add(new Claim(SquidClaimTypes.AuthMethod, method));

        if (mfaPolicyVersion != null)
            claims.Add(new Claim(SquidClaimTypes.MfaPolicyVersion, mfaPolicyVersion));

        return new ClaimsPrincipal(new ClaimsIdentity(claims, AuthenticationSchemeConstants.JwtSessionAuthenticationType));
    }
}
