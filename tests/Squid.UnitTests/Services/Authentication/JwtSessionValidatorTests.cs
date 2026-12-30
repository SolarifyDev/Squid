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
        result.ErrorKind.ShouldBe(TwoFactorErrorKinds.TwoFactorRequired);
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
            authMethods: [AuthMethodValues.Password, AuthMethodValues.Mfa, MfaFactorTypes.Totp]);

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
            [new UserAccountMfa { UserAccountId = 15, EnabledAt = DateTimeOffset.UtcNow }]);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = TestSigningKey })
            .Build();
        var tokenService = new UserTokenService(config);
        var (jwt, _) = tokenService.GenerateMfaToken(user, new VerifiedMfaSession(MfaFactorTypes.Totp, DateTimeOffset.UtcNow));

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
            authMethods: [AuthMethodValues.Password, AuthMethodValues.Mfa, MfaFactorTypes.Totp]);

        var result = await validator.ValidateAsync(principal);

        result.IsValid.ShouldBeFalse();
        result.ErrorKind.ShouldBe(TwoFactorErrorKinds.TwoFactorRequired);
    }

    [Fact]
    public async Task ValidateAsync_AuthVersionMismatch_RejectsWithSessionRevoked()
    {
        var user = CreateUser(id: 1, authVersion: 5);
        var validator = BuildValidator([user], [new AuthenticationSettings { RequireTwoFactor = false }]);
        var principal = CreatePrincipal(userId: "1", authVersion: "4", authMethods: [AuthMethodValues.Password]);

        var result = await validator.ValidateAsync(principal);

        result.IsValid.ShouldBeFalse();
        result.ErrorKind.ShouldBe(TwoFactorErrorKinds.SessionRevoked);
    }

    [Fact]
    public async Task ValidateAsync_InvalidAuthVersionClaim_RejectsWithSessionRevoked()
    {
        var user = CreateUser(id: 1, authVersion: 0);
        var validator = BuildValidator([user], [new AuthenticationSettings { RequireTwoFactor = false }]);
        var principal = CreatePrincipal(userId: "1", authVersion: "not-a-number", authMethods: [AuthMethodValues.Password]);

        var result = await validator.ValidateAsync(principal);

        result.IsValid.ShouldBeFalse();
        result.ErrorKind.ShouldBe(TwoFactorErrorKinds.SessionRevoked);
    }

    [Fact]
    public async Task ValidateAsync_DisabledUser_RejectsWithSessionRevoked()
    {
        var user = CreateUser(id: 1, authVersion: 0, isDisabled: true);
        var validator = BuildValidator([user], [new AuthenticationSettings { RequireTwoFactor = false }]);
        var principal = CreatePrincipal(userId: "1", authVersion: "0", authMethods: [AuthMethodValues.Password]);

        var result = await validator.ValidateAsync(principal);

        result.IsValid.ShouldBeFalse();
        result.ErrorKind.ShouldBe(TwoFactorErrorKinds.SessionRevoked);
    }

    [Fact]
    public async Task ValidateAsync_ServiceAccountUser_RejectsWithSessionRevoked()
    {
        var user = CreateUser(id: 1, authVersion: 0, isService: true);
        var validator = BuildValidator([user], [new AuthenticationSettings { RequireTwoFactor = false }]);
        var principal = CreatePrincipal(userId: "1", authVersion: "0", authMethods: [AuthMethodValues.Password]);

        var result = await validator.ValidateAsync(principal);

        result.IsValid.ShouldBeFalse();
        result.ErrorKind.ShouldBe(TwoFactorErrorKinds.SessionRevoked);
    }

    [Fact]
    public async Task ValidateAsync_UserNotFound_RejectsWithSessionRevoked()
    {
        var validator = BuildValidator(users: [], settings: []);
        var principal = CreatePrincipal(userId: "999", authVersion: "0", authMethods: [AuthMethodValues.Password]);

        var result = await validator.ValidateAsync(principal);

        result.IsValid.ShouldBeFalse();
        result.ErrorKind.ShouldBe(TwoFactorErrorKinds.SessionRevoked);
    }

    [Fact]
    public async Task ValidateAsync_NullPrincipal_RejectsWithSessionRevoked()
    {
        var validator = BuildValidator([CreateUser(id: 1, authVersion: 0)], settings: []);

        var result = await validator.ValidateAsync(null);

        result.IsValid.ShouldBeFalse();
        result.ErrorKind.ShouldBe(TwoFactorErrorKinds.SessionRevoked);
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
        result.ErrorKind.ShouldBe(TwoFactorErrorKinds.SessionRevoked);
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
        result.ErrorKind.ShouldBe(TwoFactorErrorKinds.SessionRevoked);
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
        result.ErrorKind.ShouldBe(TwoFactorErrorKinds.TwoFactorRequired);
    }

    [Fact]
    public async Task ValidateAsync_PasswordToken_WhenPolicyOffButUserEnrolled_RejectsWithTwoFactorRequired()
    {
        var user = CreateUser(id: 1, authVersion: 2);
        var validator = BuildValidator(
            [user],
            [new AuthenticationSettings { RequireTwoFactor = false, TwoFactorPolicyVersion = 0 }],
            [new UserAccountMfa { UserAccountId = 1, EnabledAt = DateTimeOffset.UtcNow }]);
        var principal = CreatePrincipal(userId: "1", authVersion: "2", authMethods: [AuthMethodValues.Password]);

        var result = await validator.ValidateAsync(principal);

        result.IsValid.ShouldBeFalse();
        result.ErrorKind.ShouldBe(TwoFactorErrorKinds.TwoFactorRequired);
    }

    [Fact]
    public async Task ValidateAsync_SystemAccount_RejectsWithSessionRevoked()
    {
        var user = CreateUser(id: 1, authVersion: 0);
        user.IsSystem = true;
        var validator = BuildValidator([user], [new AuthenticationSettings { RequireTwoFactor = false }]);
        var principal = CreatePrincipal(userId: "1", authVersion: "0", authMethods: [AuthMethodValues.Password]);

        var result = await validator.ValidateAsync(principal);

        result.IsValid.ShouldBeFalse();
        result.ErrorKind.ShouldBe(TwoFactorErrorKinds.SessionRevoked);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ValidateAsync_MustChangePassword_WhenPolicyOnOrUserEnrolled_RejectsWithSessionRevoked(bool requireTwoFactor, bool hasEnrollment)
    {
        var user = CreateUser(id: 7, authVersion: 3);
        user.MustChangePassword = true;
        var mfaRows = hasEnrollment
            ? new List<UserAccountMfa> { new() { UserAccountId = 7, EnabledAt = DateTimeOffset.UtcNow } }
            : new List<UserAccountMfa>();
        var validator = BuildValidator(
            [user],
            [new AuthenticationSettings { RequireTwoFactor = requireTwoFactor }],
            mfaRows);
        var principal = CreatePrincipal(
            userId: "7",
            authVersion: "3",
            authMethods: [AuthMethodValues.Password, AuthMethodValues.Mfa, MfaFactorTypes.Totp]);

        var result = await validator.ValidateAsync(principal);

        result.IsValid.ShouldBeFalse();
        result.ErrorKind.ShouldBe(TwoFactorErrorKinds.SessionRevoked);
    }

    [Fact]
    public async Task ValidateAsync_IncludedUser_WhenGlobalPolicyOff_RejectsPasswordTokenAndAcceptsMfaToken()
    {
        var user = CreateUser(id: 21, authVersion: 1);
        var policies = new List<UserTwoFactorPolicy> { new() { UserAccountId = 21, PolicyMode = TwoFactorPolicyModes.Include } };
        var validatorWithoutMfa = BuildValidator(
            [user],
            [new AuthenticationSettings { RequireTwoFactor = false }],
            mfaRows: [],
            policyRows: policies);

        var pwdPrincipal = CreatePrincipal(userId: "21", authVersion: "1", authMethods: [AuthMethodValues.Password]);
        var blocked = await validatorWithoutMfa.ValidateAsync(pwdPrincipal);
        blocked.IsValid.ShouldBeFalse();
        blocked.ErrorKind.ShouldBe(TwoFactorErrorKinds.TwoFactorRequired);

        var validatorWithMfa = BuildValidator(
            [user],
            [new AuthenticationSettings { RequireTwoFactor = false }],
            mfaRows: [new UserAccountMfa { UserAccountId = 21, EnabledAt = DateTimeOffset.UtcNow }],
            policyRows: policies);

        var mfaPrincipal = CreatePrincipal(userId: "21", authVersion: "1", authMethods: [AuthMethodValues.Password, AuthMethodValues.Mfa, MfaFactorTypes.Totp]);
        (await validatorWithMfa.ValidateAsync(mfaPrincipal)).IsValid.ShouldBeTrue();
    }

    [Fact]
    public async Task ValidateAsync_ExcludedUser_WhenGlobalPolicyOn_AllowsPasswordTokenUnlessSelfEnrolled()
    {
        var user = CreateUser(id: 22, authVersion: 0);
        var policies = new List<UserTwoFactorPolicy> { new() { UserAccountId = 22, PolicyMode = TwoFactorPolicyModes.Exclude } };
        var pwdPrincipal = CreatePrincipal(userId: "22", authVersion: "0", authMethods: [AuthMethodValues.Password]);
        var mfaPrincipal = CreatePrincipal(userId: "22", authVersion: "0", authMethods: [AuthMethodValues.Password, AuthMethodValues.Mfa, MfaFactorTypes.Totp]);

        var validatorNotEnrolled = BuildValidator(
            [user],
            [new AuthenticationSettings { RequireTwoFactor = true, TwoFactorPolicyVersion = 1 }],
            mfaRows: [],
            policyRows: policies);
        (await validatorNotEnrolled.ValidateAsync(pwdPrincipal)).IsValid.ShouldBeTrue();

        var validatorSelfEnrolled = BuildValidator(
            [user],
            [new AuthenticationSettings { RequireTwoFactor = true, TwoFactorPolicyVersion = 1 }],
            mfaRows: [new UserAccountMfa { UserAccountId = 22, EnabledAt = DateTimeOffset.UtcNow }],
            policyRows: policies);
        var pwdBlocked = await validatorSelfEnrolled.ValidateAsync(pwdPrincipal);
        pwdBlocked.IsValid.ShouldBeFalse();
        pwdBlocked.ErrorKind.ShouldBe(TwoFactorErrorKinds.TwoFactorRequired);
        (await validatorSelfEnrolled.ValidateAsync(mfaPrincipal)).IsValid.ShouldBeTrue();
    }

    private static JwtSessionValidator BuildValidator(
        List<UserAccount> users,
        List<AuthenticationSettings> settings,
        List<UserAccountMfa> mfaRows = null,
        List<UserTwoFactorPolicy> policyRows = null)
    {
        var mfaStore = mfaRows ?? [];
        var policyStore = policyRows ?? [];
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

        repository.Setup(r => r.QueryNoTracking<UserAccountMfa>(It.IsAny<Expression<Func<UserAccountMfa, bool>>>()))
            .Returns((Expression<Func<UserAccountMfa, bool>> predicate) =>
            {
                var compiled = predicate?.Compile();
                var filtered = compiled == null ? mfaStore.ToList() : mfaStore.Where(compiled).ToList();
                return filtered.AsQueryable().BuildMock();
            });

        repository.Setup(r => r.QueryNoTracking<UserTwoFactorPolicy>(It.IsAny<Expression<Func<UserTwoFactorPolicy, bool>>>()))
            .Returns((Expression<Func<UserTwoFactorPolicy, bool>> predicate) =>
            {
                var compiled = predicate?.Compile();
                var filtered = compiled == null ? policyStore.ToList() : policyStore.Where(compiled).ToList();
                return filtered.AsQueryable().BuildMock();
            });

        return new JwtSessionValidator(repository.Object);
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
        IEnumerable<string> authMethods)
    {
        var claims = new List<Claim>();

        if (userId != null)
            claims.Add(new Claim(ClaimTypes.NameIdentifier, userId));

        if (authVersion != null)
            claims.Add(new Claim(SquidClaimTypes.SignInVersion, authVersion));

        foreach (var method in authMethods)
            claims.Add(new Claim(SquidClaimTypes.AuthMethod, method));

        return new ClaimsPrincipal(new ClaimsIdentity(claims, AuthenticationSchemeConstants.JwtSessionAuthenticationType));
    }
}
