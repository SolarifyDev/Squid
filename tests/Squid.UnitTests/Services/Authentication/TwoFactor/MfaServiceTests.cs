using System.Linq;
using System.Linq.Expressions;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Query;
using Microsoft.Extensions.Time.Testing;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Account;
using Squid.Core.Services.Account.Exceptions;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.Authentication.TwoFactor;
using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Caching;
using Squid.Core.Services.Events;
using Squid.Core.Services.Teams;
using Squid.Core.Settings.Authentication;
using Squid.Message.Commands.Account;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Events;
using Squid.Message.Requests.Account;

namespace Squid.UnitTests.Services.Authentication.TwoFactor;

public class MfaServiceTests
{
    private static readonly DateTimeOffset FixedNow = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTime TokenExpiry = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);

    private readonly Mock<IRepository> _repository = new();
    private readonly Mock<IUnitOfWork> _unitOfWork = new();
    private readonly Mock<IUserTokenService> _userTokenService = new();
    private readonly Mock<ITwoFactorFactorProviderRegistry> _providerRegistry = new();
    private readonly Mock<ITwoFactorFactorProvider> _totpProvider = new();
    private readonly Mock<IMfaSecretProtector> _secretProtector = new();
    private readonly Mock<IMfaChallengeStore> _challengeStore = new();
    private readonly Mock<IMfaRecoveryCodeStore> _recoveryCodeStore = new();
    private readonly Mock<IMfaRateLimiter> _rateLimiter = new();
    private readonly Mock<IMfaClientIpResolver> _clientIpResolver = new();
    private readonly Mock<IAuthorizationService> _authorizationService = new();
    private readonly Mock<IRoleGivingTransaction> _roleGivingTransaction = new();
    private readonly Mock<IEventService> _eventService = new();
    private readonly TwoFactorAuthenticationSetting _setting = new() { Issuer = "Squid" };
    private readonly FakeTimeProvider _time = new(FixedNow);
    private readonly PasswordHasher<UserAccount> _passwordHasher = new();
    private readonly MfaLoginChallengeService _loginChallenge;
    private readonly MfaEnrollmentService _enrollment;
    private readonly MfaAccountManagementService _accountManagement;
    private readonly MfaFactorVerificationService _factorVerification;

    public MfaServiceTests()
    {
        _totpProvider.SetupGet(p => p.FactorType).Returns(MfaFactorTypes.Totp);
        _providerRegistry.SetupGet(r => r.DefaultFactorType).Returns(MfaFactorTypes.Totp);
        _providerRegistry.SetupGet(r => r.SupportedFactorTypes).Returns([MfaFactorTypes.Totp]);
        _providerRegistry.Setup(r => r.GetRequired(It.Is<string>(s => string.IsNullOrWhiteSpace(s) || string.Equals(s.Trim(), MfaFactorTypes.Totp, StringComparison.OrdinalIgnoreCase))))
            .Returns(_totpProvider.Object);
        _clientIpResolver.Setup(r => r.ResolveClientIp()).Returns("198.51.100.10");
        _authorizationService
            .Setup(a => a.CheckPermissionAsync(It.IsAny<PermissionCheckRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PermissionCheckResult.Denied("not granted"));

        _userTokenService.Setup(t => t.GenerateToken(It.IsAny<UserAccount>()))
            .Returns(("pwd-jwt", TokenExpiry));
        _userTokenService.Setup(t => t.GenerateMfaToken(It.IsAny<UserAccount>(), It.IsAny<VerifiedMfaSession>()))
            .Returns(("mfa-jwt", TokenExpiry));

        SetupAuthSettings(null);
        SetupUserPolicies();
        SetupUserMfas();
        SetupUsers();

        _factorVerification = new MfaFactorVerificationService(
            _repository.Object,
            _providerRegistry.Object,
            _secretProtector.Object,
            _rateLimiter.Object,
            _clientIpResolver.Object,
            _time);

        _loginChallenge = new MfaLoginChallengeService(
            _repository.Object,
            _unitOfWork.Object,
            _userTokenService.Object,
            _providerRegistry.Object,
            _secretProtector.Object,
            _challengeStore.Object,
            _recoveryCodeStore.Object,
            _rateLimiter.Object,
            _clientIpResolver.Object,
            _eventService.Object,
            _time);

        _enrollment = new MfaEnrollmentService(
            _repository.Object,
            _unitOfWork.Object,
            _userTokenService.Object,
            _providerRegistry.Object,
            _secretProtector.Object,
            _challengeStore.Object,
            _recoveryCodeStore.Object,
            _rateLimiter.Object,
            _clientIpResolver.Object,
            _eventService.Object,
            _setting,
            _time);

        _accountManagement = new MfaAccountManagementService(
            _repository.Object,
            _unitOfWork.Object,
            _factorVerification,
            _challengeStore.Object,
            _recoveryCodeStore.Object,
            _rateLimiter.Object,
            _clientIpResolver.Object,
            _authorizationService.Object,
            _eventService.Object,
            _setting,
            _roleGivingTransaction.Object,
            _time);
    }

    #region Login Matrix

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task EvaluatePostPasswordLogin_MustChangePassword_WhenMfaApplies_ReturnsPasswordChangeChallengeWithoutJwt(bool enrolled, bool policyOn)
    {
        var user = CreateUser(1, "alice", mustChangePassword: true);
        if (enrolled) SetupUserMfas(CreateEnabledMfa(1));
        SetupAuthSettings(new AuthenticationSettings { RequireTwoFactor = policyOn, TwoFactorPolicyVersion = policyOn ? 2 : 0 });

        var issued = new IssuedMfaChallenge(Guid.NewGuid(), "pwd-challenge-raw", FixedNow.AddMinutes(5));
        _challengeStore.Setup(s => s.CreateAsync(1, MfaChallengePurposes.PasswordChange, It.IsAny<CancellationToken>()))
            .ReturnsAsync(issued);

        var result = await _loginChallenge.EvaluatePostPasswordLoginAsync(user);

        result.Stage.ShouldBe(LoginStages.PasswordChangeRequired);
        result.MustChangePassword.ShouldBeTrue();
        result.ChallengeToken.ShouldBe("pwd-challenge-raw");
        result.ChallengeExpiresAtUtc.ShouldBe(issued.ExpiresAtUtc);
        result.AccessToken.ShouldBeNull();
        result.ExpiresAtUtc.ShouldBeNull();
        _userTokenService.Verify(t => t.GenerateToken(It.IsAny<UserAccount>()), Times.Never);
        _userTokenService.Verify(t => t.GenerateMfaToken(It.IsAny<UserAccount>(), It.IsAny<VerifiedMfaSession>()), Times.Never);
    }

    [Fact]
    public async Task EvaluatePostPasswordLogin_MustChangePassword_WhenPolicyOffAndUnenrolled_PreservesLegacyDirectSignInWithMustChangeFlag()
    {
        var user = CreateUser(1, "alice", mustChangePassword: true);
        SetupAuthSettings(new AuthenticationSettings { RequireTwoFactor = false, TwoFactorPolicyVersion = 0 });

        var result = await _loginChallenge.EvaluatePostPasswordLoginAsync(user);

        result.Stage.ShouldBe(LoginStages.Authenticated);
        result.MustChangePassword.ShouldBeTrue();
        result.AccessToken.ShouldBe("pwd-jwt");
        result.ChallengeToken.ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EvaluatePostPasswordLogin_EnrolledUser_ReturnsTotpChallengeRegardlessOfPolicy(bool policyOn)
    {
        var user = CreateUser(1, "alice");
        SetupUserMfas(CreateEnabledMfa(1));
        SetupAuthSettings(new AuthenticationSettings { RequireTwoFactor = policyOn, TwoFactorPolicyVersion = policyOn ? 3 : 0 });

        var issued = new IssuedMfaChallenge(Guid.NewGuid(), "verify-challenge-raw", FixedNow.AddMinutes(5));
        _challengeStore.Setup(s => s.CreateAsync(1, MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(issued);

        var result = await _loginChallenge.EvaluatePostPasswordLoginAsync(user);

        result.Stage.ShouldBe(LoginStages.MfaRequired);
        result.FactorType.ShouldBe(MfaFactorTypes.Totp);
        result.MustChangePassword.ShouldBeFalse();
        result.ChallengeToken.ShouldBe("verify-challenge-raw");
        result.ChallengeExpiresAtUtc.ShouldBe(issued.ExpiresAtUtc);
        result.AccessToken.ShouldBeNull();
        _userTokenService.Verify(t => t.GenerateToken(It.IsAny<UserAccount>()), Times.Never);
        _userTokenService.Verify(t => t.GenerateMfaToken(It.IsAny<UserAccount>(), It.IsAny<VerifiedMfaSession>()), Times.Never);
    }

    [Fact]
    public async Task EvaluatePostPasswordLogin_UnenrolledAndPolicyOn_EnsuresMasterKeyAndReturnsEnrollmentChallenge()
    {
        var user = CreateUser(1, "alice");
        SetupAuthSettings(new AuthenticationSettings { RequireTwoFactor = true, TwoFactorPolicyVersion = 1 });

        var issued = new IssuedMfaChallenge(Guid.NewGuid(), "enroll-challenge-raw", FixedNow.AddMinutes(5));
        _challengeStore.Setup(s => s.CreateAsync(1, MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(issued);

        var result = await _loginChallenge.EvaluatePostPasswordLoginAsync(user);

        result.Stage.ShouldBe(LoginStages.EnrollmentRequired);
        result.ChallengeToken.ShouldBe("enroll-challenge-raw");
        result.AccessToken.ShouldBeNull();
        _secretProtector.Verify(p => p.EnsureMasterKeyReady(), Times.Once);
        _userTokenService.Verify(t => t.GenerateToken(It.IsAny<UserAccount>()), Times.Never);
    }

    [Fact]
    public async Task EvaluatePostPasswordLogin_UnenrolledAndPolicyOn_MasterKeyMissing_Throws()
    {
        var user = CreateUser(1, "alice");
        SetupAuthSettings(new AuthenticationSettings { RequireTwoFactor = true, TwoFactorPolicyVersion = 1 });
        _secretProtector.Setup(p => p.EnsureMasterKeyReady()).Throws(new MfaMasterKeyRequiredException());

        await Should.ThrowAsync<MfaMasterKeyRequiredException>(() => _loginChallenge.EvaluatePostPasswordLoginAsync(user));

        _challengeStore.Verify(s => s.CreateAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EvaluatePostPasswordLogin_UnenrolledAndPolicyOff_IssuesStandardJwt()
    {
        var user = CreateUser(1, "alice");
        SetupAuthSettings(new AuthenticationSettings { RequireTwoFactor = false, TwoFactorPolicyVersion = 0 });

        var result = await _loginChallenge.EvaluatePostPasswordLoginAsync(user);

        result.Stage.ShouldBe(LoginStages.Authenticated);
        result.AccessToken.ShouldBe("pwd-jwt");
        result.ExpiresAtUtc.ShouldBe(TokenExpiry);
        result.ChallengeToken.ShouldBeNull();
        result.MustChangePassword.ShouldBeFalse();
        _userTokenService.Verify(t => t.GenerateToken(user), Times.Once);
    }

    #endregion

    #region CompletePasswordChangeChallenge

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("12345")]
    public async Task CompletePasswordChangeChallenge_InvalidPassword_ThrowsArgumentException(string newPassword)
    {
        await Should.ThrowAsync<ArgumentException>(() => _loginChallenge.CompletePasswordChangeChallengeAsync(
            new CompletePasswordChangeChallengeCommand { ChallengeToken = "tok", NewPassword = newPassword }));

        _challengeStore.Verify(s => s.ValidateActiveAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CompletePasswordChangeChallenge_Valid_ClearsMustChangeBumpsAuthVersionAndEvaluatesNextStage()
    {
        var user = CreateUser(1, "alice", mustChangePassword: true, authVersion: 2);
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.PasswordChange };
        SetupUsers(user);
        SetupAuthSettings(new AuthenticationSettings { RequireTwoFactor = true, TwoFactorPolicyVersion = 5 });

        _challengeStore.Setup(s => s.ValidateActiveAsync("raw-pwd-tok", MfaChallengePurposes.PasswordChange, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);
        _challengeStore.Setup(s => s.TryConsumeAsync(challenge.Id, MfaChallengePurposes.PasswordChange, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var enrollChallenge = new IssuedMfaChallenge(Guid.NewGuid(), "enroll-after-pwd", FixedNow.AddMinutes(5));
        _challengeStore.Setup(s => s.CreateAsync(1, MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(enrollChallenge);

        var result = await _loginChallenge.CompletePasswordChangeChallengeAsync(new CompletePasswordChangeChallengeCommand
        {
            ChallengeToken = "raw-pwd-tok",
            NewPassword = "NewStrongPassword!"
        });

        user.MustChangePassword.ShouldBeFalse();
        user.SignInVersion.ShouldBe(3);
        _passwordHasher.VerifyHashedPassword(user, user.PasswordHash, "NewStrongPassword!").ShouldBe(PasswordVerificationResult.Success);
        result.Stage.ShouldBe(LoginStages.EnrollmentRequired);
        result.ChallengeToken.ShouldBe("enroll-after-pwd");
        result.AccessToken.ShouldBeNull();
        _challengeStore.Verify(s => s.RevokeUserChallengesAsync(1, It.IsAny<CancellationToken>()), Times.Once);
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CompletePasswordChangeChallenge_StaleChallengeWhenMustChangePasswordIsFalse_ThrowsInvalidWithoutMutating()
    {
        var user = CreateUser(1, "alice", mustChangePassword: false, authVersion: 2);
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.PasswordChange };
        SetupUsers(user);

        _challengeStore.Setup(s => s.ValidateActiveAsync("stale-pwd-tok", MfaChallengePurposes.PasswordChange, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);

        await Should.ThrowAsync<MfaChallengeInvalidException>(() => _loginChallenge.CompletePasswordChangeChallengeAsync(
            new CompletePasswordChangeChallengeCommand { ChallengeToken = "stale-pwd-tok", NewPassword = "NewStrongPassword!" }));

        user.SignInVersion.ShouldBe(2);
        _challengeStore.Verify(s => s.TryConsumeAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _challengeStore.Verify(s => s.RevokeUserChallengesAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CompletePasswordChangeChallenge_AlreadyConsumed_ThrowsInvalid()
    {
        var user = CreateUser(1, "alice", mustChangePassword: true, authVersion: 2);
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.PasswordChange };
        SetupUsers(user);

        _challengeStore.Setup(s => s.ValidateActiveAsync("raw-pwd-tok", MfaChallengePurposes.PasswordChange, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);
        _challengeStore.Setup(s => s.TryConsumeAsync(challenge.Id, MfaChallengePurposes.PasswordChange, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        await Should.ThrowAsync<MfaChallengeInvalidException>(() => _loginChallenge.CompletePasswordChangeChallengeAsync(
            new CompletePasswordChangeChallengeCommand { ChallengeToken = "raw-pwd-tok", NewPassword = "NewStrongPassword!" }));

        user.SignInVersion.ShouldBe(2);
        user.MustChangePassword.ShouldBeTrue();
    }

    #endregion

    #region StartEnrollment & Idempotency

    [Fact]
    public async Task StartEnrollment_FreshUser_ProtectsSecretAndPersistsPendingRow()
    {
        var user = CreateUser(1, "alice");
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.Enrollment };
        SetupUsers(user);

        _challengeStore.Setup(s => s.ValidateActiveAsync("enroll-tok", MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);
        _totpProvider.Setup(p => p.CreateEnrollment("Squid", "alice"))
            .Returns(new TwoFactorEnrollmentMaterial("RAWSECRET", "MANUALKEY", "otpauth://totp/Squid:alice?secret=RAWSECRET"));
        _secretProtector.Setup(p => p.Protect("RAWSECRET", 1)).Returns("ENC:RAWSECRET");

        UserAccountMfa inserted = null;
        _repository.Setup(r => r.InsertAsync(It.IsAny<UserAccountMfa>(), It.IsAny<CancellationToken>()))
            .Callback<UserAccountMfa, CancellationToken>((m, _) => inserted = m)
            .Returns(Task.CompletedTask);

        var setup = await _enrollment.StartEnrollmentAsync(new StartMfaEnrollmentCommand { ChallengeToken = "enroll-tok" });

        setup.FactorType.ShouldBe(MfaFactorTypes.Totp);
        setup.ManualEntryKey.ShouldBe("MANUALKEY");
        setup.OtpAuthUri.ShouldBe("otpauth://totp/Squid:alice?secret=RAWSECRET");
        setup.Issuer.ShouldBe("Squid");
        setup.AccountName.ShouldBe("alice");

        inserted.ShouldNotBeNull();
        inserted.UserAccountId.ShouldBe(1);
        inserted.PendingSecretCiphertext.ShouldBe("ENC:RAWSECRET");
        inserted.SecretCiphertext.ShouldBeNull();
        inserted.EnabledAt.ShouldBeNull();
        _secretProtector.Verify(p => p.EnsureMasterKeyReady(), Times.Once);
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task StartEnrollment_RetryWithExistingPendingSecret_IsIdempotentAndReusesPendingSecret()
    {
        var user = CreateUser(1, "alice");
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.Enrollment };
        var existingPending = new UserAccountMfa
        {
            UserAccountId = 1,
            FactorType = MfaFactorTypes.Totp,
            PendingSecretCiphertext = "ENC:EXISTING",
            PendingEnrollmentScope = $"challenge:{challenge.Id:N}",
            EnabledAt = null,
            UpdatedAt = FixedNow
        };
        SetupUsers(user);
        SetupUserMfas(existingPending);
        SetupMfaExecuteUpdate(existingPending);

        _challengeStore.Setup(s => s.ValidateActiveAsync("enroll-tok", MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);
        _secretProtector.Setup(p => p.Unprotect("ENC:EXISTING", 1)).Returns("EXISTING_RAW");
        _totpProvider.Setup(p => p.BuildEnrollmentFromSecret("EXISTING_RAW", "Squid", "alice"))
            .Returns(new TwoFactorEnrollmentMaterial("EXISTING_RAW", "MANUAL_EXISTING", "otpauth://totp/Squid:alice?secret=EXISTING_RAW"));

        var setup = await _enrollment.StartEnrollmentAsync(new StartMfaEnrollmentCommand { ChallengeToken = "enroll-tok", FactorType = MfaFactorTypes.Totp });

        setup.ManualEntryKey.ShouldBe("MANUAL_EXISTING");
        _totpProvider.Verify(p => p.CreateEnrollment(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        _repository.Verify(r => r.InsertAsync(It.IsAny<UserAccountMfa>(), It.IsAny<CancellationToken>()), Times.Never);
        _repository.Verify(r => r.UpdateAsync(It.IsAny<UserAccountMfa>(), It.IsAny<CancellationToken>()), Times.Never);
        VerifyMfaExecuteUpdateCalled(Times.Once());
    }

    [Fact]
    public async Task StartEnrollment_PendingSecretPastReuseCutoff_GeneratesFreshSecret()
    {
        var user = CreateUser(1, "alice");
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.Enrollment };
        var nearlyExpiredPending = new UserAccountMfa
        {
            UserAccountId = 1,
            FactorType = MfaFactorTypes.Totp,
            PendingSecretCiphertext = "ENC:STALE",
            PendingEnrollmentScope = $"challenge:{challenge.Id:N}",
            EnabledAt = null,
            UpdatedAt = FixedNow.AddSeconds(-(_setting.ChallengeLifetimeSeconds / 2) - 5)
        };
        SetupUsers(user);
        SetupUserMfas(nearlyExpiredPending);
        SetupMfaExecuteUpdate(nearlyExpiredPending);

        _challengeStore.Setup(s => s.ValidateActiveAsync("enroll-tok", MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);
        _totpProvider.Setup(p => p.CreateEnrollment("Squid", "alice"))
            .Returns(new TwoFactorEnrollmentMaterial("FRESH_RAW", "MANUAL_FRESH", "otpauth://totp/Squid:alice?secret=FRESH_RAW"));
        _secretProtector.Setup(p => p.Protect("FRESH_RAW", 1)).Returns("ENC:FRESH");

        var setup = await _enrollment.StartEnrollmentAsync(new StartMfaEnrollmentCommand { ChallengeToken = "enroll-tok", FactorType = MfaFactorTypes.Totp });

        setup.ManualEntryKey.ShouldBe("MANUAL_FRESH");
        _totpProvider.Verify(p => p.CreateEnrollment("Squid", "alice"), Times.Once);
        VerifyMfaExecuteUpdateCalled(Times.Once());
    }

    [Fact]
    public async Task StartEnrollment_AlreadyEnrolled_ThrowsMfaAlreadyEnrolled()
    {
        var user = CreateUser(1, "alice");
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.Enrollment };
        SetupUsers(user);
        SetupUserMfas(CreateEnabledMfa(1));

        _challengeStore.Setup(s => s.ValidateActiveAsync("enroll-tok", MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);

        await Should.ThrowAsync<MfaAlreadyEnrolledException>(() => _enrollment.StartEnrollmentAsync(
            new StartMfaEnrollmentCommand { ChallengeToken = "enroll-tok" }));
    }

    [Fact]
    public async Task StartEnrollment_UserMustChangePassword_ThrowsChallengeInvalid()
    {
        var user = CreateUser(1, "alice", mustChangePassword: true);
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.Enrollment };
        SetupUsers(user);

        _challengeStore.Setup(s => s.ValidateActiveAsync("enroll-tok", MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);

        await Should.ThrowAsync<MfaChallengeInvalidException>(() => _enrollment.StartEnrollmentAsync(
            new StartMfaEnrollmentCommand { ChallengeToken = "enroll-tok" }));

        _totpProvider.Verify(p => p.CreateEnrollment(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        _repository.Verify(r => r.InsertAsync(It.IsAny<UserAccountMfa>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task StartEnrollment_ExistingClearedRowAfterReset_UpdatesPendingSecretAtomically()
    {
        var user = CreateUser(1, "alice");
        var clearedRow = new UserAccountMfa
        {
            UserAccountId = 1,
            FactorType = MfaFactorTypes.Totp,
            PendingSecretCiphertext = null,
            SecretCiphertext = null,
            EnabledAt = null
        };
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.Enrollment };
        SetupUsers(user);
        SetupUserMfas(clearedRow);
        SetupMfaExecuteUpdate(clearedRow);

        _challengeStore.Setup(s => s.ValidateActiveAsync("enroll-tok", MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);
        _totpProvider.Setup(p => p.CreateEnrollment("Squid", "alice"))
            .Returns(new TwoFactorEnrollmentMaterial("RAWNEW", "MANUALNEW", "otpauth://totp/Squid:alice?secret=RAWNEW"));
        _secretProtector.Setup(p => p.Protect("RAWNEW", 1)).Returns("ENC:RAWNEW");

        var setup = await _enrollment.StartEnrollmentAsync(new StartMfaEnrollmentCommand { ChallengeToken = "enroll-tok" });

        setup.ManualEntryKey.ShouldBe("MANUALNEW");
        _repository.Verify(r => r.InsertAsync(It.IsAny<UserAccountMfa>(), It.IsAny<CancellationToken>()), Times.Never);
        VerifyMfaExecuteUpdateCalled(Times.Once());
    }

    #endregion

    #region ConfirmEnrollment

    [Fact]
    public async Task ConfirmEnrollment_ValidCode_ActivatesMfaBumpsAuthVersionGeneratesRecoveryCodesEmitsAuditAndIssuesMfaJwt()
    {
        var user = CreateUser(1, "alice", authVersion: 2);
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.Enrollment };
        var mfa = new UserAccountMfa
        {
            UserAccountId = 1,
            FactorType = MfaFactorTypes.Totp,
            PendingSecretCiphertext = "ENC:PENDING",
            PendingEnrollmentScope = $"challenge:{challenge.Id:N}",
            UpdatedAt = FixedNow
        };
        SetupUsers(user);
        SetupUserMfas(mfa);
        SetupAuthSettings(new AuthenticationSettings { RequireTwoFactor = true, TwoFactorPolicyVersion = 7 });
        SetupMfaExecuteUpdate(mfa, new UserAccountMfa { UserAccountId = 2, PendingSecretCiphertext = mfa.PendingSecretCiphertext, PendingEnrollmentScope = mfa.PendingEnrollmentScope });

        _challengeStore.Setup(s => s.ValidateActiveAsync("enroll-tok", MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);
        _challengeStore.Setup(s => s.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _secretProtector.Setup(p => p.Unprotect("ENC:PENDING", 1)).Returns("RAW_PENDING");
        _totpProvider.Setup(p => p.Verify("RAW_PENDING", "123456", FixedNow, null))
            .Returns(TwoFactorVerificationResult.Matched(999L));
        _challengeStore.Setup(s => s.TryConsumeAsync(challenge.Id, MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _recoveryCodeStore.Setup(s => s.GenerateAndReplaceAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<string> { "ABCD-1234", "EFGH-5678" });

        RecordEventRequest recordedEvent = null;
        _eventService.Setup(e => e.RecordAsync(It.IsAny<RecordEventRequest>(), It.IsAny<CancellationToken>()))
            .Callback<RecordEventRequest, CancellationToken>((r, _) => recordedEvent = r)
            .Returns(Task.CompletedTask);

        VerifiedMfaSession verifiedSession = null;
        _userTokenService.Setup(t => t.GenerateMfaToken(user, It.IsAny<VerifiedMfaSession>()))
            .Callback<UserAccount, VerifiedMfaSession>((_, s) => verifiedSession = s)
            .Returns(("mfa-jwt-enrolled", TokenExpiry));

        var result = await _enrollment.ConfirmEnrollmentAsync(new ConfirmMfaEnrollmentCommand { ChallengeToken = "enroll-tok", Code = "123456" });

        result.Stage.ShouldBe(LoginStages.Authenticated);
        result.FactorType.ShouldBe(MfaFactorTypes.Totp);
        result.AccessToken.ShouldBe("mfa-jwt-enrolled");
        result.RecoveryCodes.ShouldBe(new[] { "ABCD-1234", "EFGH-5678" });

        user.SignInVersion.ShouldBe(3);
        VerifyMfaExecuteUpdateCalled(Times.Once());
        _repository.Verify(r => r.UpdateAsync(user, It.IsAny<CancellationToken>()), Times.Once);
        _challengeStore.Verify(s => s.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()), Times.Once);
        _challengeStore.Verify(s => s.RevokeUserChallengesAsync(1, It.IsAny<CancellationToken>()), Times.Once);

        verifiedSession.ShouldNotBeNull();
        verifiedSession.FactorType.ShouldBe(MfaFactorTypes.Totp);
        verifiedSession.AuthenticatedAtUtc.ShouldBe(FixedNow);

        _rateLimiter.Verify(r => r.AcquireAttemptAsync("user:1", "198.51.100.10", It.IsAny<CancellationToken>()), Times.Once);
        _rateLimiter.Verify(r => r.ReleaseSuccessAsync("user:1", "198.51.100.10", It.IsAny<CancellationToken>()), Times.Once);
        recordedEvent.ShouldNotBeNull();
        recordedEvent.Category.ShouldBe(EventCategory.UserTwoFactorEnrolled);
        recordedEvent.SpaceId.ShouldBe(0);
        recordedEvent.DocumentId.ShouldBe(1);
        var refsJson = JsonSerializer.Serialize(recordedEvent.References);
        refsJson.ShouldContain("alice");
        refsJson.ShouldNotContain("RAW_PENDING");
        refsJson.ShouldNotContain("ENC:PENDING");
        refsJson.ShouldNotContain("ABCD-1234");
    }

    [Fact]
    public async Task ConfirmEnrollment_InvalidCode_ReservesAttemptRecordsRateLimitFailureAndThrowsWithoutActivating()
    {
        var user = CreateUser(1, "alice");
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.Enrollment };
        var mfa = new UserAccountMfa { UserAccountId = 1, FactorType = MfaFactorTypes.Totp, PendingSecretCiphertext = "ENC:PENDING", PendingEnrollmentScope = $"challenge:{challenge.Id:N}", UpdatedAt = FixedNow };
        SetupUsers(user);
        SetupUserMfas(mfa);

        _challengeStore.Setup(s => s.ValidateActiveAsync("enroll-tok", MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);
        _challengeStore.Setup(s => s.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _secretProtector.Setup(p => p.Unprotect("ENC:PENDING", 1)).Returns("RAW_PENDING");
        _totpProvider.Setup(p => p.Verify("RAW_PENDING", "000000", FixedNow, null))
            .Returns(TwoFactorVerificationResult.Invalid);

        await Should.ThrowAsync<MfaVerificationFailedException>(() => _enrollment.ConfirmEnrollmentAsync(
            new ConfirmMfaEnrollmentCommand { ChallengeToken = "enroll-tok", Code = "000000" }));

        user.SignInVersion.ShouldBe(0);
        VerifyMfaExecuteUpdateCalled(Times.Never());
        _challengeStore.Verify(s => s.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()), Times.Once);
        _rateLimiter.Verify(r => r.AcquireAttemptAsync("user:1", "198.51.100.10", It.IsAny<CancellationToken>()), Times.Once);
        _rateLimiter.Verify(r => r.ReleaseSuccessAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _challengeStore.Verify(s => s.TryConsumeAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ConfirmEnrollment_ChallengeAlreadyConsumed_ThrowsWithoutActivating()
    {
        var user = CreateUser(1, "alice");
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.Enrollment };
        var mfa = new UserAccountMfa { UserAccountId = 1, FactorType = MfaFactorTypes.Totp, PendingSecretCiphertext = "ENC:PENDING", PendingEnrollmentScope = $"challenge:{challenge.Id:N}", UpdatedAt = FixedNow };
        SetupUsers(user);
        SetupUserMfas(mfa);

        _challengeStore.Setup(s => s.ValidateActiveAsync("enroll-tok", MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);
        _challengeStore.Setup(s => s.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _secretProtector.Setup(p => p.Unprotect("ENC:PENDING", 1)).Returns("RAW_PENDING");
        _totpProvider.Setup(p => p.Verify("RAW_PENDING", "123456", FixedNow, null))
            .Returns(TwoFactorVerificationResult.Matched(999L));
        _challengeStore.Setup(s => s.TryConsumeAsync(challenge.Id, MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        await Should.ThrowAsync<MfaChallengeInvalidException>(() => _enrollment.ConfirmEnrollmentAsync(
            new ConfirmMfaEnrollmentCommand { ChallengeToken = "enroll-tok", Code = "123456" }));

        user.SignInVersion.ShouldBe(0);
        VerifyMfaExecuteUpdateCalled(Times.Never());
        _recoveryCodeStore.Verify(r => r.GenerateAndReplaceAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ConfirmEnrollment_UserMustChangePassword_ThrowsChallengeInvalid()
    {
        var user = CreateUser(1, "alice", mustChangePassword: true);
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.Enrollment };
        var mfa = new UserAccountMfa { UserAccountId = 1, FactorType = MfaFactorTypes.Totp, PendingSecretCiphertext = "ENC:PENDING", PendingEnrollmentScope = $"challenge:{challenge.Id:N}", UpdatedAt = FixedNow };
        SetupUsers(user);
        SetupUserMfas(mfa);

        _challengeStore.Setup(s => s.ValidateActiveAsync("enroll-tok", MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);

        await Should.ThrowAsync<MfaChallengeInvalidException>(() => _enrollment.ConfirmEnrollmentAsync(
            new ConfirmMfaEnrollmentCommand { ChallengeToken = "enroll-tok", Code = "123456" }));

        _challengeStore.Verify(s => s.TryReserveAttemptAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        VerifyMfaExecuteUpdateCalled(Times.Never());
    }

    [Fact]
    public async Task ConfirmEnrollment_AttemptCapExhausted_ThrowsChallengeLockedWithoutVerifyingCode()
    {
        var user = CreateUser(1, "alice");
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.Enrollment, ExpiresAt = FixedNow.AddMinutes(5), FailedAttempts = _setting.MaxChallengeAttempts };
        var mfa = new UserAccountMfa { UserAccountId = 1, FactorType = MfaFactorTypes.Totp, PendingSecretCiphertext = "ENC:PENDING", PendingEnrollmentScope = $"challenge:{challenge.Id:N}", UpdatedAt = FixedNow };
        SetupUsers(user);
        SetupUserMfas(mfa);

        _challengeStore.Setup(s => s.ValidateActiveAsync("enroll-tok", MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);
        _challengeStore.Setup(s => s.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        _challengeStore.Setup(s => s.GetByIdAsync(challenge.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);

        await Should.ThrowAsync<MfaChallengeLockedException>(() => _enrollment.ConfirmEnrollmentAsync(
            new ConfirmMfaEnrollmentCommand { ChallengeToken = "enroll-tok", Code = "123456" }));

        _totpProvider.Verify(p => p.Verify(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<long?>()), Times.Never);
        VerifyMfaExecuteUpdateCalled(Times.Never());
    }

    [Fact]
    public async Task ConfirmEnrollment_ConcurrentDoubleActivation_ExecuteUpdateReturnsZero_ThrowsAlreadyEnrolled()
    {
        var user = CreateUser(1, "alice", authVersion: 2);
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.Enrollment };
        var pending = new UserAccountMfa { UserAccountId = 1, FactorType = MfaFactorTypes.Totp, PendingSecretCiphertext = "ENC:PENDING", PendingEnrollmentScope = $"challenge:{challenge.Id:N}", UpdatedAt = FixedNow };
        var enrolled = CreateEnabledMfa(1);
        SetupUsers(user);
        var mfaReads = 0;
        _repository.Setup(r => r.QueryNoTracking(It.IsAny<Expression<Func<UserAccountMfa, bool>>>()))
            .Returns((Expression<Func<UserAccountMfa, bool>> predicate) =>
                (mfaReads++ == 0 ? new[] { pending } : new[] { enrolled }).AsQueryable().Where(predicate).BuildMock());
        SetupMfaExecuteUpdate(enrolled);

        _challengeStore.Setup(s => s.ValidateActiveAsync("enroll-tok", MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);
        _challengeStore.Setup(s => s.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _secretProtector.Setup(p => p.Unprotect("ENC:PENDING", 1)).Returns("RAW_PENDING");
        _totpProvider.Setup(p => p.Verify("RAW_PENDING", "123456", FixedNow, null))
            .Returns(TwoFactorVerificationResult.Matched(999L));
        _challengeStore.Setup(s => s.TryConsumeAsync(challenge.Id, MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        await Should.ThrowAsync<MfaAlreadyEnrolledException>(() => _enrollment.ConfirmEnrollmentAsync(
            new ConfirmMfaEnrollmentCommand { ChallengeToken = "enroll-tok", Code = "123456" }));

        user.SignInVersion.ShouldBe(2);
        _recoveryCodeStore.Verify(r => r.GenerateAndReplaceAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _userTokenService.Verify(t => t.GenerateMfaToken(It.IsAny<UserAccount>(), It.IsAny<VerifiedMfaSession>()), Times.Never);
    }

    [Fact]
    public async Task ConfirmEnrollment_StalePendingSecret_ExecuteUpdateReturnsZero_ThrowsChallengeInvalid()
    {
        var user = CreateUser(1, "alice", authVersion: 2);
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.Enrollment };
        var pending = new UserAccountMfa { UserAccountId = 1, FactorType = MfaFactorTypes.Totp, PendingSecretCiphertext = "ENC:PENDING", PendingEnrollmentScope = $"challenge:{challenge.Id:N}", UpdatedAt = FixedNow };
        SetupUsers(user);
        SetupUserMfas(pending);
        SetupMfaExecuteUpdate(new UserAccountMfa { UserAccountId = 1, PendingSecretCiphertext = "ENC:REPLACED" });

        _challengeStore.Setup(s => s.ValidateActiveAsync("enroll-tok", MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);
        _challengeStore.Setup(s => s.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _secretProtector.Setup(p => p.Unprotect("ENC:PENDING", 1)).Returns("RAW_PENDING");
        _totpProvider.Setup(p => p.Verify("RAW_PENDING", "123456", FixedNow, null))
            .Returns(TwoFactorVerificationResult.Matched(999L));
        _challengeStore.Setup(s => s.TryConsumeAsync(challenge.Id, MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        await Should.ThrowAsync<MfaChallengeInvalidException>(() => _enrollment.ConfirmEnrollmentAsync(
            new ConfirmMfaEnrollmentCommand { ChallengeToken = "enroll-tok", Code = "123456" }));
    }

    #endregion

    #region VerifyLoginChallenge

    [Fact]
    public async Task VerifyLoginChallenge_ValidTotp_UpdatesTimestepAtomicallyConsumesChallengeAndIssuesMfaJwt()
    {
        var user = CreateUser(1, "alice");
        var mfa = CreateEnabledMfa(1, lastAcceptedTimestep: 100L);
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.LoginVerify };
        SetupUsers(user);
        SetupUserMfas(mfa);
        SetupAuthSettings(new AuthenticationSettings { RequireTwoFactor = true, TwoFactorPolicyVersion = 4 });

        _challengeStore.Setup(s => s.ValidateActiveAsync("verify-tok", MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);
        _challengeStore.Setup(s => s.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _secretProtector.Setup(p => p.Unprotect("ENC:ACTIVE", 1)).Returns("RAW_ACTIVE");
        _totpProvider.Setup(p => p.Verify("RAW_ACTIVE", "654321", FixedNow, 100L))
            .Returns(TwoFactorVerificationResult.Matched(101L));
        SetupMfaExecuteUpdate(mfa, CreateEnabledMfa(2));
        _challengeStore.Setup(s => s.TryConsumeAsync(challenge.Id, MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        VerifiedMfaSession verifiedSession = null;
        _userTokenService.Setup(t => t.GenerateMfaToken(user, It.IsAny<VerifiedMfaSession>()))
            .Callback<UserAccount, VerifiedMfaSession>((_, s) => verifiedSession = s)
            .Returns(("mfa-login-jwt", TokenExpiry));

        var result = await _loginChallenge.VerifyLoginChallengeAsync(new VerifyMfaChallengeCommand
        {
            ChallengeToken = "verify-tok",
            Code = "654321"
        });

        result.Stage.ShouldBe(LoginStages.Authenticated);
        result.AccessToken.ShouldBe("mfa-login-jwt");
        result.MustChangePassword.ShouldBeFalse();

        verifiedSession.ShouldNotBeNull();
        verifiedSession.FactorType.ShouldBe(MfaFactorTypes.Totp);
        _challengeStore.Verify(s => s.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()), Times.Once);
        _rateLimiter.Verify(r => r.AcquireAttemptAsync("user:1", "198.51.100.10", It.IsAny<CancellationToken>()), Times.Once);
        _rateLimiter.Verify(r => r.ReleaseSuccessAsync("user:1", "198.51.100.10", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task VerifyLoginChallenge_NonTimestepFactorProvider_SucceedsWithoutTimestepUpdate()
    {
        var user = CreateUser(1, "alice");
        var mfa = new UserAccountMfa
        {
            UserAccountId = 1,
            FactorType = "custom_otp",
            SecretCiphertext = "ENC:CUSTOM",
            EnabledAt = FixedNow.AddDays(-1)
        };
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.LoginVerify };
        var customProvider = new Mock<ITwoFactorFactorProvider>();
        customProvider.SetupGet(p => p.FactorType).Returns("custom_otp");
        customProvider.Setup(p => p.Verify("RAW_CUSTOM", "verified-token", FixedNow, null))
            .Returns(TwoFactorVerificationResult.Matched());
        _providerRegistry.Setup(r => r.GetRequired("custom_otp")).Returns(customProvider.Object);

        SetupUsers(user);
        SetupUserMfas(mfa);
        _challengeStore.Setup(s => s.ValidateActiveAsync("verify-custom", MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);
        _challengeStore.Setup(s => s.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _secretProtector.Setup(p => p.Unprotect("ENC:CUSTOM", 1)).Returns("RAW_CUSTOM");
        _challengeStore.Setup(s => s.TryConsumeAsync(challenge.Id, MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _userTokenService.Setup(t => t.GenerateMfaToken(user, It.Is<VerifiedMfaSession>(s => s.FactorType == "custom_otp")))
            .Returns(("custom-jwt", TokenExpiry));

        var result = await _loginChallenge.VerifyLoginChallengeAsync(new VerifyMfaChallengeCommand
        {
            ChallengeToken = "verify-custom",
            Code = "verified-token"
        });

        result.Stage.ShouldBe(LoginStages.Authenticated);
        result.AccessToken.ShouldBe("custom-jwt");
        VerifyMfaExecuteUpdateCalled(Times.Never());
    }

    [Fact]
    public async Task VerifyLoginChallenge_NonTimestepFactorProvider_RejectsFactorReplacedAfterVerification()
    {
        var user = CreateUser(1, "alice");
        var verifiedSnapshot = new UserAccountMfa
        {
            UserAccountId = 1,
            FactorType = "custom_otp",
            SecretCiphertext = "ENC:OLD",
            EnabledAt = FixedNow.AddDays(-1)
        };
        var replacement = new UserAccountMfa
        {
            UserAccountId = 1,
            FactorType = "custom_otp",
            SecretCiphertext = "ENC:NEW",
            EnabledAt = FixedNow
        };
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.LoginVerify };
        var customProvider = new Mock<ITwoFactorFactorProvider>();
        customProvider.SetupGet(p => p.FactorType).Returns("custom_otp");
        customProvider.Setup(p => p.Verify("RAW_OLD", "verified-token", FixedNow, null))
            .Returns(TwoFactorVerificationResult.Matched());
        _providerRegistry.Setup(r => r.GetRequired("custom_otp")).Returns(customProvider.Object);

        SetupUsers(user);
        SetupUserMfas(verifiedSnapshot);
        _repository.Setup(r => r.FirstOrDefaultAsync(
                It.IsAny<Expression<Func<UserAccountMfa, bool>>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((Expression<Func<UserAccountMfa, bool>> predicate, CancellationToken _) =>
                predicate.Compile()(replacement) ? replacement : null);
        _challengeStore.Setup(s => s.ValidateActiveAsync("verify-custom", MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);
        _challengeStore.Setup(s => s.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _secretProtector.Setup(p => p.Unprotect("ENC:OLD", 1)).Returns("RAW_OLD");
        _challengeStore.Setup(s => s.TryConsumeAsync(challenge.Id, MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        await Should.ThrowAsync<MfaVerificationFailedException>(() => _loginChallenge.VerifyLoginChallengeAsync(
            new VerifyMfaChallengeCommand { ChallengeToken = "verify-custom", Code = "verified-token" }));

        _challengeStore.Verify(s => s.TryConsumeAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _userTokenService.Verify(t => t.GenerateMfaToken(It.IsAny<UserAccount>(), It.IsAny<VerifiedMfaSession>()), Times.Never);
        _rateLimiter.Verify(r => r.ReleaseSuccessAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task VerifyLoginChallenge_InvalidTotp_ReservesAttemptRecordsRateLimitFailureAndThrows()
    {
        var user = CreateUser(1, "alice");
        var mfa = CreateEnabledMfa(1, lastAcceptedTimestep: 100L);
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.LoginVerify };
        SetupUsers(user);
        SetupUserMfas(mfa);

        _challengeStore.Setup(s => s.ValidateActiveAsync("verify-tok", MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);
        _challengeStore.Setup(s => s.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _secretProtector.Setup(p => p.Unprotect("ENC:ACTIVE", 1)).Returns("RAW_ACTIVE");
        _totpProvider.Setup(p => p.Verify("RAW_ACTIVE", "000000", FixedNow, 100L))
            .Returns(TwoFactorVerificationResult.Invalid);

        await Should.ThrowAsync<MfaVerificationFailedException>(() => _loginChallenge.VerifyLoginChallengeAsync(
            new VerifyMfaChallengeCommand { ChallengeToken = "verify-tok", Code = "000000" }));

        _challengeStore.Verify(s => s.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()), Times.Once);
        _rateLimiter.Verify(r => r.AcquireAttemptAsync("user:1", "198.51.100.10", It.IsAny<CancellationToken>()), Times.Once);
        _rateLimiter.Verify(r => r.ReleaseSuccessAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _userTokenService.Verify(t => t.GenerateMfaToken(It.IsAny<UserAccount>(), It.IsAny<VerifiedMfaSession>()), Times.Never);
    }

    [Fact]
    public async Task VerifyLoginChallenge_ConcurrentTotpReplayGuardRejects_ReservesAttemptRecordsRateLimitFailureAndThrowsWithoutJwt()
    {
        var user = CreateUser(1, "alice");
        var mfa = CreateEnabledMfa(1, lastAcceptedTimestep: 100L);
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.LoginVerify };
        SetupUsers(user);
        SetupUserMfas(mfa);

        _challengeStore.Setup(s => s.ValidateActiveAsync("verify-tok", MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);
        _challengeStore.Setup(s => s.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _secretProtector.Setup(p => p.Unprotect("ENC:ACTIVE", 1)).Returns("RAW_ACTIVE");
        _totpProvider.Setup(p => p.Verify("RAW_ACTIVE", "654321", FixedNow, 100L))
            .Returns(TwoFactorVerificationResult.Matched(101L));
        SetupMfaExecuteUpdate(CreateEnabledMfa(1, lastAcceptedTimestep: 101L));

        await Should.ThrowAsync<MfaVerificationFailedException>(() => _loginChallenge.VerifyLoginChallengeAsync(
            new VerifyMfaChallengeCommand { ChallengeToken = "verify-tok", Code = "654321" }));

        _challengeStore.Verify(s => s.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()), Times.Once);
        _rateLimiter.Verify(r => r.AcquireAttemptAsync("user:1", "198.51.100.10", It.IsAny<CancellationToken>()), Times.Once);
        _rateLimiter.Verify(r => r.ReleaseSuccessAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _challengeStore.Verify(s => s.TryConsumeAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _userTokenService.Verify(t => t.GenerateMfaToken(It.IsAny<UserAccount>(), It.IsAny<VerifiedMfaSession>()), Times.Never);
    }

    [Fact]
    public async Task VerifyLoginChallenge_FactorReplacedAfterVerification_RejectsStaleProofWithoutJwt()
    {
        var user = CreateUser(1, "alice");
        var verifiedSnapshot = CreateEnabledMfa(1, secretCiphertext: "ENC:OLD", lastAcceptedTimestep: 100L);
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.LoginVerify };
        SetupUsers(user);
        SetupUserMfas(verifiedSnapshot);

        _challengeStore.Setup(s => s.ValidateActiveAsync("verify-tok", MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);
        _challengeStore.Setup(s => s.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _secretProtector.Setup(p => p.Unprotect("ENC:OLD", 1)).Returns("RAW_OLD");
        _totpProvider.Setup(p => p.Verify("RAW_OLD", "654321", FixedNow, 100L))
            .Returns(TwoFactorVerificationResult.Matched(101L));
        SetupMfaExecuteUpdate(CreateEnabledMfa(1, secretCiphertext: "ENC:NEW", lastAcceptedTimestep: null));

        await Should.ThrowAsync<MfaVerificationFailedException>(() => _loginChallenge.VerifyLoginChallengeAsync(
            new VerifyMfaChallengeCommand { ChallengeToken = "verify-tok", Code = "654321" }));

        _challengeStore.Verify(s => s.TryConsumeAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _userTokenService.Verify(t => t.GenerateMfaToken(It.IsAny<UserAccount>(), It.IsAny<VerifiedMfaSession>()), Times.Never);
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("123456", "ABCD-1234")]
    public async Task VerifyLoginChallenge_MissingOrBothCodesProvided_ThrowsWithoutBurningAttemptOrRateLimit(string code, string recoveryCode)
    {
        var user = CreateUser(1, "alice");
        var mfa = CreateEnabledMfa(1);
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.LoginVerify };
        SetupUsers(user);
        SetupUserMfas(mfa);

        _challengeStore.Setup(s => s.ValidateActiveAsync("verify-tok", MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);

        await Should.ThrowAsync<MfaVerificationFailedException>(() => _loginChallenge.VerifyLoginChallengeAsync(
            new VerifyMfaChallengeCommand { ChallengeToken = "verify-tok", Code = code, RecoveryCode = recoveryCode }));

        _challengeStore.Verify(s => s.TryReserveAttemptAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _rateLimiter.Verify(r => r.AcquireAttemptAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _rateLimiter.Verify(r => r.RecordFailureAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task VerifyLoginChallenge_ValidRecoveryCode_RevokesFactorBumpsAuthVersionEmitsAuditAndRequiresReEnrollmentWithoutJwt()
    {
        var user = CreateUser(1, "alice", authVersion: 5);
        var mfa = CreateEnabledMfa(1, lastAcceptedTimestep: 100L);
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.LoginVerify };
        SetupUsers(user);
        SetupUserMfas(mfa);

        _challengeStore.Setup(s => s.ValidateActiveAsync("verify-tok", MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);
        _challengeStore.Setup(s => s.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _recoveryCodeStore.Setup(s => s.TryConsumeAsync(1, "RCVR-9999", It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _challengeStore.Setup(s => s.TryConsumeAsync(challenge.Id, MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        var callOrder = new List<string>();
        _challengeStore.Setup(s => s.RevokeUserChallengesAsync(1, It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("revoke"))
            .Returns(Task.CompletedTask);

        var reEnrollChallenge = new IssuedMfaChallenge(Guid.NewGuid(), "re-enroll-tok", FixedNow.AddMinutes(5));
        _challengeStore.Setup(s => s.CreateAsync(1, MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .Callback(() => callOrder.Add("create"))
            .ReturnsAsync(reEnrollChallenge);

        RecordEventRequest recordedEvent = null;
        _eventService.Setup(e => e.RecordAsync(It.IsAny<RecordEventRequest>(), It.IsAny<CancellationToken>()))
            .Callback<RecordEventRequest, CancellationToken>((r, _) => recordedEvent = r)
            .Returns(Task.CompletedTask);

        var result = await _loginChallenge.VerifyLoginChallengeAsync(new VerifyMfaChallengeCommand
        {
            ChallengeToken = "verify-tok",
            RecoveryCode = "RCVR-9999"
        });

        result.Stage.ShouldBe(LoginStages.EnrollmentRequired);
        result.ChallengeToken.ShouldBe("re-enroll-tok");
        result.ChallengeExpiresAtUtc.ShouldBe(reEnrollChallenge.ExpiresAtUtc);
        result.AccessToken.ShouldBeNull();
        result.ExpiresAtUtc.ShouldBeNull();

        mfa.SecretCiphertext.ShouldBeNull();
        mfa.PendingSecretCiphertext.ShouldBeNull();
        mfa.EnabledAt.ShouldBeNull();
        mfa.LastAcceptedTimestep.ShouldBeNull();
        mfa.ReenrollmentRequired.ShouldBeTrue();
        user.SignInVersion.ShouldBe(6);

        callOrder.ShouldBe(new[] { "revoke", "create" });
        _recoveryCodeStore.Verify(r => r.RevokeAllAsync(1, It.IsAny<CancellationToken>()), Times.Once);
        _rateLimiter.Verify(r => r.AcquireAttemptAsync("user:1", "198.51.100.10", It.IsAny<CancellationToken>()), Times.Once);
        _rateLimiter.Verify(r => r.ReleaseSuccessAsync("user:1", "198.51.100.10", It.IsAny<CancellationToken>()), Times.Once);
        _rateLimiter.Verify(r => r.RecordFailureAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _userTokenService.Verify(t => t.GenerateToken(It.IsAny<UserAccount>()), Times.Never);
        _userTokenService.Verify(t => t.GenerateMfaToken(It.IsAny<UserAccount>(), It.IsAny<VerifiedMfaSession>()), Times.Never);

        recordedEvent.ShouldNotBeNull();
        recordedEvent.Category.ShouldBe(EventCategory.UserRecoveryCodeUsed);
        recordedEvent.SpaceId.ShouldBe(0);
        recordedEvent.DocumentId.ShouldBe(1);
        var refsJson = JsonSerializer.Serialize(recordedEvent.References);
        refsJson.ShouldContain("alice");
        refsJson.ShouldNotContain("RCVR-9999");
    }

    [Fact]
    public async Task VerifyLoginChallenge_InvalidRecoveryCode_ReservesAttemptRecordsRateLimitFailureAndLeavesFactorIntact()
    {
        var user = CreateUser(1, "alice", authVersion: 5);
        var mfa = CreateEnabledMfa(1, lastAcceptedTimestep: 100L);
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.LoginVerify };
        SetupUsers(user);
        SetupUserMfas(mfa);

        _challengeStore.Setup(s => s.ValidateActiveAsync("verify-tok", MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);
        _challengeStore.Setup(s => s.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);
        _recoveryCodeStore.Setup(s => s.TryConsumeAsync(1, "BAD-CODE", It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        await Should.ThrowAsync<MfaVerificationFailedException>(() => _loginChallenge.VerifyLoginChallengeAsync(
            new VerifyMfaChallengeCommand { ChallengeToken = "verify-tok", RecoveryCode = "BAD-CODE" }));

        mfa.EnabledAt.ShouldNotBeNull();
        user.SignInVersion.ShouldBe(5);
        _challengeStore.Verify(s => s.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()), Times.Once);
        _challengeStore.Verify(s => s.CreateAsync(1, MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()), Times.Never);
        _rateLimiter.Verify(r => r.AcquireAttemptAsync("user:1", "198.51.100.10", It.IsAny<CancellationToken>()), Times.Once);
        _rateLimiter.Verify(r => r.ReleaseSuccessAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task VerifyLoginChallenge_RecoveryCodeWhenMasterKeyUnavailable_FailsBeforeRevokingFactor()
    {
        var user = CreateUser(1, "alice", authVersion: 5);
        var mfa = CreateEnabledMfa(1, lastAcceptedTimestep: 100L);
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.LoginVerify };
        SetupUsers(user);
        SetupUserMfas(mfa);

        _challengeStore.Setup(s => s.ValidateActiveAsync("verify-tok", MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);
        _secretProtector.Setup(p => p.EnsureMasterKeyReady())
            .Throws(new MfaMasterKeyRequiredException());

        await Should.ThrowAsync<MfaMasterKeyRequiredException>(() => _loginChallenge.VerifyLoginChallengeAsync(
            new VerifyMfaChallengeCommand { ChallengeToken = "verify-tok", RecoveryCode = "RCVR-9999" }));

        mfa.EnabledAt.ShouldNotBeNull();
        user.SignInVersion.ShouldBe(5);
        _challengeStore.Verify(s => s.TryReserveAttemptAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _recoveryCodeStore.Verify(r => r.TryConsumeAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _recoveryCodeStore.Verify(r => r.RevokeAllAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ConfirmSelfEnrollment_StagesUserSignInVersionAfterRecoveryCodes_AndMapsConcurrencyConflict()
    {
        var user = CreateUser(1, "alice", authVersion: 4);
        var pending = new UserAccountMfa { UserAccountId = 1, FactorType = MfaFactorTypes.Totp, PendingSecretCiphertext = "ENC:PENDING", PendingEnrollmentScope = "self:1:v4", UpdatedAt = FixedNow };
        SetupUsers(user);
        SetupUserMfas(pending);
        SetupMfaExecuteUpdate(pending);

        _secretProtector.Setup(p => p.Unprotect("ENC:PENDING", 1)).Returns("RAW_PENDING");
        _totpProvider.Setup(p => p.Verify("RAW_PENDING", "123456", FixedNow, null))
            .Returns(TwoFactorVerificationResult.Matched(500L));

        int signInVersionWhenGeneratingRecoveryCodes = -1;
        _recoveryCodeStore.Setup(r => r.GenerateAndReplaceAsync(1, It.IsAny<CancellationToken>()))
            .Callback(() => signInVersionWhenGeneratingRecoveryCodes = user.SignInVersion)
            .ReturnsAsync(new List<string> { "ABCD-1234" });

        _unitOfWork.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DbUpdateConcurrencyException("concurrent user change"));

        await Should.ThrowAsync<UserAccountConcurrentChangeException>(() => _enrollment.ConfirmSelfEnrollmentAsync(
            1, new ConfirmSelfMfaEnrollmentCommand { Code = "123456" }));

        signInVersionWhenGeneratingRecoveryCodes.ShouldBe(4);
        user.SignInVersion.ShouldBe(5);
        _repository.Verify(r => r.ClearChangeTracker(), Times.Once);
    }

    [Fact]
    public void AuthMethodClaims_TryExtractVerifiedMfa_MissingFactorClaim_ReturnsNull()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(SquidClaimTypes.AuthMethod, AuthMethodValues.Password),
            new Claim(SquidClaimTypes.AuthMethod, AuthMethodValues.Mfa),
            new Claim(SquidClaimTypes.AuthTime, FixedNow.ToUnixTimeSeconds().ToString())
        }, "Bearer"));

        AuthMethodClaims.TryExtractVerifiedMfa(principal).ShouldBeNull();
    }

    [Fact]
    public async Task EvaluatePostPasswordLogin_WhenReenrollmentRequiredAndGlobalPolicyOff_StillForcesEnrollment()
    {
        var user = CreateUser(1, "alice");
        SetupUsers(user);
        SetupAuthSettings(new AuthenticationSettings { RequireTwoFactor = false });
        SetupUserMfas(new UserAccountMfa
        {
            UserAccountId = 1,
            FactorType = MfaFactorTypes.Totp,
            EnabledAt = null,
            ReenrollmentRequired = true,
            UpdatedAt = FixedNow
        });

        var enrollChallenge = new IssuedMfaChallenge(Guid.NewGuid(), "re-enroll-tok", FixedNow.AddMinutes(5));
        _challengeStore.Setup(s => s.CreateAsync(1, MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(enrollChallenge);

        var response = await _loginChallenge.EvaluatePostPasswordLoginAsync(user);

        response.Stage.ShouldBe(LoginStages.EnrollmentRequired);
        response.ChallengeToken.ShouldBe("re-enroll-tok");
        response.AccessToken.ShouldBeNull();
        _userTokenService.Verify(t => t.GenerateToken(It.IsAny<UserAccount>()), Times.Never);
    }

    [Fact]
    public async Task ConfirmSelfEnrollment_NotStartedOrExpired_ThrowsDistinctChallengeExceptions()
    {
        var user = CreateUser(1, "alice");
        SetupUsers(user);
        SetupUserMfas();

        await Should.ThrowAsync<MfaChallengeInvalidException>(() => _enrollment.ConfirmSelfEnrollmentAsync(
            1, new ConfirmSelfMfaEnrollmentCommand { Code = "123456" }));

        SetupUserMfas(new UserAccountMfa
        {
            UserAccountId = 1,
            FactorType = MfaFactorTypes.Totp,
            PendingSecretCiphertext = "ENC:EXPIRED",
            PendingEnrollmentScope = "self:1:v0",
            UpdatedAt = FixedNow.AddSeconds(-_setting.ChallengeLifetimeSeconds - 5)
        });

        await Should.ThrowAsync<MfaChallengeExpiredException>(() => _enrollment.ConfirmSelfEnrollmentAsync(
            1, new ConfirmSelfMfaEnrollmentCommand { Code = "123456" }));
    }

    [Fact]
    public async Task StartEnrollment_InvalidChallengeWhenMasterKeyMissing_ThrowsChallengeInvalidNotMasterKeyOracle()
    {
        _challengeStore.Setup(s => s.ValidateActiveAsync("bad-tok", MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new MfaChallengeInvalidException());
        _secretProtector.Setup(p => p.EnsureMasterKeyReady()).Throws(new MfaMasterKeyRequiredException());

        await Should.ThrowAsync<MfaChallengeInvalidException>(() => _enrollment.StartEnrollmentAsync(
            new StartMfaEnrollmentCommand { ChallengeToken = "bad-tok" }));

        _secretProtector.Verify(p => p.EnsureMasterKeyReady(), Times.Never);
        _rateLimiter.Verify(r => r.EnsureAnonymousIpAllowedAsync("198.51.100.10", It.IsAny<CancellationToken>()), Times.Once);
        _rateLimiter.Verify(r => r.RecordAnonymousIpFailureAsync("198.51.100.10", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void TwoFactorFactorProviderRegistry_ExposesSupportedFactorsAndThrowsUnsupported()
    {
        var registry = new TwoFactorFactorProviderRegistry([_totpProvider.Object]);

        registry.SupportedFactorTypes.ShouldBe([MfaFactorTypes.Totp]);
        registry.DefaultFactorType.ShouldBe(MfaFactorTypes.Totp);
        registry.GetRequired(null).ShouldBeSameAs(_totpProvider.Object);
        registry.GetRequired("TOTP").ShouldBeSameAs(_totpProvider.Object);
        Should.Throw<MfaUnsupportedFactorException>(() => registry.GetRequired("webauthn"));
    }

    [Fact]
    public async Task VerifyLoginChallenge_UserMustChangePassword_ThrowsChallengeInvalid()
    {
        var user = CreateUser(1, "alice", mustChangePassword: true);
        var mfa = CreateEnabledMfa(1);
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.LoginVerify };
        SetupUsers(user);
        SetupUserMfas(mfa);

        _challengeStore.Setup(s => s.ValidateActiveAsync("verify-tok", MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);

        await Should.ThrowAsync<MfaChallengeInvalidException>(() => _loginChallenge.VerifyLoginChallengeAsync(
            new VerifyMfaChallengeCommand { ChallengeToken = "verify-tok", Code = "654321" }));

        _challengeStore.Verify(s => s.TryReserveAttemptAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _userTokenService.Verify(t => t.GenerateMfaToken(It.IsAny<UserAccount>(), It.IsAny<VerifiedMfaSession>()), Times.Never);
    }

    [Fact]
    public async Task VerifyLoginChallenge_AttemptCapExhausted_ThrowsChallengeLockedWithoutVerifying()
    {
        var user = CreateUser(1, "alice");
        var mfa = CreateEnabledMfa(1, lastAcceptedTimestep: 100L);
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.LoginVerify, ExpiresAt = FixedNow.AddMinutes(5), FailedAttempts = _setting.MaxChallengeAttempts };
        SetupUsers(user);
        SetupUserMfas(mfa);

        _challengeStore.Setup(s => s.ValidateActiveAsync("verify-tok", MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);
        _challengeStore.Setup(s => s.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        _challengeStore.Setup(s => s.GetByIdAsync(challenge.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);

        await Should.ThrowAsync<MfaChallengeLockedException>(() => _loginChallenge.VerifyLoginChallengeAsync(
            new VerifyMfaChallengeCommand { ChallengeToken = "verify-tok", Code = "654321" }));

        _totpProvider.Verify(p => p.Verify(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<long?>()), Times.Never);
        _recoveryCodeStore.Verify(r => r.TryConsumeAsync(It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task VerifyLoginChallenge_ExpiredDuringAttemptReservation_ThrowsChallengeExpired()
    {
        var user = CreateUser(1, "alice");
        var mfa = CreateEnabledMfa(1, lastAcceptedTimestep: 100L);
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.LoginVerify, ExpiresAt = FixedNow.AddSeconds(-1) };
        SetupUsers(user);
        SetupUserMfas(mfa);

        _challengeStore.Setup(s => s.ValidateActiveAsync("verify-tok", MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);
        _challengeStore.Setup(s => s.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        _challengeStore.Setup(s => s.GetByIdAsync(challenge.Id, It.IsAny<CancellationToken>()))
            .ReturnsAsync(challenge);

        await Should.ThrowAsync<MfaChallengeExpiredException>(() => _loginChallenge.VerifyLoginChallengeAsync(
            new VerifyMfaChallengeCommand { ChallengeToken = "verify-tok", Code = "654321" }));
    }

    #endregion

    #region Self-Service Status, Enrollment, Disable & Recovery Codes

    [Fact]
    public async Task GetMyStatus_ReturnsEnrollmentRecoveryCodeCountAndPolicyFlag()
    {
        var enabledAt = FixedNow.AddDays(-2);
        SetupUsers(CreateUser(1, "alice"));
        SetupUserMfas(new UserAccountMfa { UserAccountId = 1, FactorType = MfaFactorTypes.Totp, EnabledAt = enabledAt, SecretCiphertext = "ENC" });
        SetupAuthSettings(new AuthenticationSettings { RequireTwoFactor = true, TwoFactorPolicyVersion = 2 });
        _recoveryCodeStore.Setup(r => r.CountUnusedAsync(1, It.IsAny<CancellationToken>())).ReturnsAsync(8);

        var status = await _accountManagement.GetMyStatusAsync(1);

        status.Enabled.ShouldBeTrue();
        status.FactorType.ShouldBe(MfaFactorTypes.Totp);
        status.EnabledAt.ShouldBe(enabledAt);
        status.UnusedRecoveryCodeCount.ShouldBe(8);
        status.RequiredByPolicy.ShouldBeTrue();
    }

    [Fact]
    public async Task GetMyStatus_ServiceAccount_ReportsRequiredByPolicyFalseEvenWhenPolicyOn()
    {
        SetupUsers(CreateUser(2, "ci-bot", isService: true));
        SetupUserMfas();
        SetupAuthSettings(new AuthenticationSettings { RequireTwoFactor = true, TwoFactorPolicyVersion = 2 });
        _recoveryCodeStore.Setup(r => r.CountUnusedAsync(2, It.IsAny<CancellationToken>())).ReturnsAsync(0);

        var status = await _accountManagement.GetMyStatusAsync(2);

        status.Enabled.ShouldBeFalse();
        status.RequiredByPolicy.ShouldBeFalse();
    }

    [Fact]
    public async Task StartSelfEnrollment_ServiceOrSystemAccount_ThrowsNotSupported()
    {
        var serviceUser = CreateUser(2, "ci-bot", isService: true);
        SetupUsers(serviceUser);

        await Should.ThrowAsync<MfaNotSupportedForAccountException>(() => _enrollment.StartSelfEnrollmentAsync(
            2, new StartSelfMfaEnrollmentCommand { CurrentPassword = "Password123!", FactorType = MfaFactorTypes.Totp }));
    }

    [Fact]
    public async Task StartSelfEnrollment_UserMustChangePassword_ThrowsNotSupported()
    {
        var user = CreateUser(1, "alice", mustChangePassword: true);
        SetupUsers(user);

        await Should.ThrowAsync<MfaNotSupportedForAccountException>(() => _enrollment.StartSelfEnrollmentAsync(
            1, new StartSelfMfaEnrollmentCommand { CurrentPassword = "Password123!", FactorType = MfaFactorTypes.Totp }));
    }

    [Fact]
    public async Task StartSelfEnrollment_WrongCurrentPassword_ThrowsUnauthorizedWithoutCreatingPendingSecret()
    {
        var user = CreateUser(1, "alice", password: "Password123!");
        SetupUsers(user);

        await Should.ThrowAsync<UnauthorizedAccessException>(() => _enrollment.StartSelfEnrollmentAsync(
            1, new StartSelfMfaEnrollmentCommand { CurrentPassword = "WrongPassword!", FactorType = MfaFactorTypes.Totp }));

        _rateLimiter.Verify(r => r.AcquireAttemptAsync("user:1", "198.51.100.10", It.IsAny<CancellationToken>()), Times.Once);
        _rateLimiter.Verify(r => r.RefundAttemptAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _totpProvider.Verify(p => p.CreateEnrollment(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        _repository.Verify(r => r.InsertAsync(It.IsAny<UserAccountMfa>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ConfirmSelfEnrollment_ValidCode_ActivatesIncrementsAuthVersionAndUpgradesSessionJwt()
    {
        var user = CreateUser(1, "alice", authVersion: 3);
        var mfa = new UserAccountMfa { UserAccountId = 1, FactorType = MfaFactorTypes.Totp, PendingSecretCiphertext = "ENC:SELF", PendingEnrollmentScope = "self:1:v3", UpdatedAt = FixedNow };
        SetupUsers(user);
        SetupUserMfas(mfa);
        SetupAuthSettings(new AuthenticationSettings { RequireTwoFactor = false, TwoFactorPolicyVersion = 3 });
        SetupMfaExecuteUpdate(mfa);

        _secretProtector.Setup(p => p.Unprotect("ENC:SELF", 1)).Returns("RAW_SELF");
        _totpProvider.Setup(p => p.Verify("RAW_SELF", "112233", FixedNow, null))
            .Returns(TwoFactorVerificationResult.Matched(500L));
        _recoveryCodeStore.Setup(r => r.GenerateAndReplaceAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<string> { "SELF-0001" });

        var result = await _enrollment.ConfirmSelfEnrollmentAsync(1, new ConfirmSelfMfaEnrollmentCommand { Code = "112233" });

        result.AccessToken.ShouldBe("mfa-jwt");
        result.RecoveryCodes.ShouldBe(new[] { "SELF-0001" });
        user.SignInVersion.ShouldBe(4);
        VerifyMfaExecuteUpdateCalled(Times.Once());
        _repository.Verify(r => r.UpdateAsync(user, It.IsAny<CancellationToken>()), Times.Once);
        _challengeStore.Verify(s => s.RevokeUserChallengesAsync(1, It.IsAny<CancellationToken>()), Times.Once);
        _eventService.Verify(e => e.RecordAsync(It.Is<RecordEventRequest>(r => r.Category == EventCategory.UserTwoFactorEnrolled && r.DocumentId == 1), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ConfirmSelfEnrollment_ConcurrentDoubleActivation_ExecuteUpdateReturnsZero_ThrowsAlreadyEnrolled()
    {
        var user = CreateUser(1, "alice", authVersion: 3);
        var pending = new UserAccountMfa { UserAccountId = 1, FactorType = MfaFactorTypes.Totp, PendingSecretCiphertext = "ENC:SELF", PendingEnrollmentScope = "self:1:v3", UpdatedAt = FixedNow };
        var enrolled = CreateEnabledMfa(1);
        SetupUsers(user);
        var mfaReads = 0;
        _repository.Setup(r => r.QueryNoTracking(It.IsAny<Expression<Func<UserAccountMfa, bool>>>()))
            .Returns((Expression<Func<UserAccountMfa, bool>> predicate) =>
                (mfaReads++ == 0 ? new[] { pending } : new[] { enrolled }).AsQueryable().Where(predicate).BuildMock());
        SetupMfaExecuteUpdate(enrolled);

        _secretProtector.Setup(p => p.Unprotect("ENC:SELF", 1)).Returns("RAW_SELF");
        _totpProvider.Setup(p => p.Verify("RAW_SELF", "112233", FixedNow, null))
            .Returns(TwoFactorVerificationResult.Matched(500L));

        await Should.ThrowAsync<MfaAlreadyEnrolledException>(() => _enrollment.ConfirmSelfEnrollmentAsync(
            1,
            new ConfirmSelfMfaEnrollmentCommand { Code = "112233" }));

        user.SignInVersion.ShouldBe(3);
        _recoveryCodeStore.Verify(r => r.GenerateAndReplaceAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
        _userTokenService.Verify(t => t.GenerateMfaToken(It.IsAny<UserAccount>(), It.IsAny<VerifiedMfaSession>()), Times.Never);
    }

    [Fact]
    public async Task DisableSelf_WhenPolicyRequiresTwoFactor_ThrowsForbiddenByPolicy()
    {
        var user = CreateUser(1, "alice", password: "CurrentPassword123");
        SetupUsers(user);
        SetupUserMfas(CreateEnabledMfa(1));
        SetupAuthSettings(new AuthenticationSettings { RequireTwoFactor = true, TwoFactorPolicyVersion = 1 });

        await Should.ThrowAsync<MfaDisableForbiddenByPolicyException>(() => _accountManagement.DisableSelfAsync(1, new DisableSelfMfaCommand
        {
            CurrentPassword = "CurrentPassword123",
            Code = "123456"
        }));

        _recoveryCodeStore.Verify(r => r.RevokeAllAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task DisableSelf_WhenPolicyOff_ValidPasswordAndTotp_DisablesMfaAndEmitsAudit()
    {
        var user = CreateUser(1, "alice", password: "CurrentPassword123");
        var mfa = CreateEnabledMfa(1, lastAcceptedTimestep: 100L);
        SetupUsers(user);
        SetupUserMfas(mfa);
        SetupAuthSettings(new AuthenticationSettings { RequireTwoFactor = false, TwoFactorPolicyVersion = 0 });

        _secretProtector.Setup(p => p.Unprotect("ENC:ACTIVE", 1)).Returns("RAW_ACTIVE");
        _totpProvider.Setup(p => p.Verify("RAW_ACTIVE", "123456", FixedNow, 100L))
            .Returns(TwoFactorVerificationResult.Matched(101L));
        SetupMfaExecuteUpdate(mfa);

        await _accountManagement.DisableSelfAsync(1, new DisableSelfMfaCommand
        {
            CurrentPassword = "CurrentPassword123",
            Code = "123456"
        });

        mfa.SecretCiphertext.ShouldBeNull();
        mfa.PendingSecretCiphertext.ShouldBeNull();
        mfa.EnabledAt.ShouldBeNull();
        mfa.LastAcceptedTimestep.ShouldBeNull();
        _recoveryCodeStore.Verify(r => r.RevokeAllAsync(1, It.IsAny<CancellationToken>()), Times.Once);
        _challengeStore.Verify(c => c.RevokeUserChallengesAsync(1, It.IsAny<CancellationToken>()), Times.Once);
        _eventService.Verify(e => e.RecordAsync(It.Is<RecordEventRequest>(r => r.Category == EventCategory.UserTwoFactorDisabled && r.DocumentId == 1), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DisableSelf_WrongCurrentPassword_RecordsRateLimitFailureAndThrowsUnauthorized()
    {
        var user = CreateUser(1, "alice", password: "CurrentPassword123");
        SetupUsers(user);
        SetupUserMfas(CreateEnabledMfa(1));
        SetupAuthSettings(new AuthenticationSettings { RequireTwoFactor = false });

        var ex = await Should.ThrowAsync<UnauthorizedAccessException>(() => _accountManagement.DisableSelfAsync(1, new DisableSelfMfaCommand
        {
            CurrentPassword = "WrongPassword",
            Code = "123456"
        }));

        ex.Message.ShouldContain("Current password is incorrect");
        _rateLimiter.Verify(r => r.AcquireAttemptAsync("user:1", "198.51.100.10", It.IsAny<CancellationToken>()), Times.Once);
        _rateLimiter.Verify(r => r.RefundAttemptAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RotateRecoveryCodes_ValidPasswordAndTotp_GeneratesNewCodesAndEmitsAudit()
    {
        var user = CreateUser(1, "alice", password: "CurrentPassword123");
        var mfa = CreateEnabledMfa(1, lastAcceptedTimestep: 100L);
        SetupUsers(user);
        SetupUserMfas(mfa);

        _secretProtector.Setup(p => p.Unprotect("ENC:ACTIVE", 1)).Returns("RAW_ACTIVE");
        _totpProvider.Setup(p => p.Verify("RAW_ACTIVE", "123456", FixedNow, 100L))
            .Returns(TwoFactorVerificationResult.Matched(101L));
        SetupMfaExecuteUpdate(mfa);
        _recoveryCodeStore.Setup(r => r.GenerateAndReplaceAsync(1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<string> { "NEW1-AAAA", "NEW2-BBBB" });

        var result = await _accountManagement.RotateRecoveryCodesAsync(1, new RotateMfaRecoveryCodesCommand
        {
            CurrentPassword = "CurrentPassword123",
            Code = "123456"
        });

        result.RecoveryCodes.ShouldBe(new[] { "NEW1-AAAA", "NEW2-BBBB" });
        _eventService.Verify(e => e.RecordAsync(It.Is<RecordEventRequest>(r => r.Category == EventCategory.UserRecoveryCodesRotated && r.DocumentId == 1), It.IsAny<CancellationToken>()), Times.Once);
    }

    #endregion

    #region Admin Reset

    [Fact]
    public async Task ResetUserMfa_OperatorValidTotp_ClearsTargetMfaIncrementsTargetAuthVersionAndEmitsAudit()
    {
        var operatorUser = CreateUser(1, "admin", authVersion: 1);
        var targetUser = CreateUser(2, "bob", authVersion: 4);
        var operatorMfa = CreateEnabledMfa(1, secretCiphertext: "ENC:ADMIN", lastAcceptedTimestep: 200L);
        var targetMfa = CreateEnabledMfa(2, secretCiphertext: "ENC:BOB", lastAcceptedTimestep: 50L);

        SetupUsers(operatorUser, targetUser);
        SetupUserMfas(operatorMfa, targetMfa);

        _secretProtector.Setup(p => p.Unprotect("ENC:ADMIN", 1)).Returns("RAW_ADMIN");
        _totpProvider.Setup(p => p.Verify("RAW_ADMIN", "777888", FixedNow, 200L))
            .Returns(TwoFactorVerificationResult.Matched(201L));
        SetupMfaExecuteUpdate(operatorMfa, targetMfa);

        RecordEventRequest recordedEvent = null;
        _eventService.Setup(e => e.RecordAsync(It.IsAny<RecordEventRequest>(), It.IsAny<CancellationToken>()))
            .Callback<RecordEventRequest, CancellationToken>((r, _) => recordedEvent = r)
            .Returns(Task.CompletedTask);

        await _accountManagement.ResetUserMfaAsync(operatorUserId: 1, new ResetUserMfaCommand { UserId = 2, OperatorVerificationCode = "777888" });

        targetMfa.SecretCiphertext.ShouldBeNull();
        targetMfa.PendingSecretCiphertext.ShouldBeNull();
        targetMfa.EnabledAt.ShouldBeNull();
        targetMfa.LastAcceptedTimestep.ShouldBeNull();

        targetUser.SignInVersion.ShouldBe(5);
        operatorUser.SignInVersion.ShouldBe(1);
        _recoveryCodeStore.Verify(r => r.RevokeAllAsync(2, It.IsAny<CancellationToken>()), Times.Once);
        _challengeStore.Verify(c => c.RevokeUserChallengesAsync(2, It.IsAny<CancellationToken>()), Times.Once);

        recordedEvent.ShouldNotBeNull();
        recordedEvent.Category.ShouldBe(EventCategory.UserTwoFactorReset);
        recordedEvent.SpaceId.ShouldBe(0);
        recordedEvent.DocumentId.ShouldBe(2);
        var refsJson = JsonSerializer.Serialize(recordedEvent.References);
        refsJson.ShouldContain("bob");
        refsJson.ShouldContain("2");
        refsJson.ShouldNotContain("777888");
        refsJson.ShouldNotContain("RAW_ADMIN");
    }

    [Fact]
    public async Task ResetUserMfa_TargetBecomesAdminDuringVerification_RechecksPermissionBeforeReset()
    {
        var permissionChecks = new List<string>();
        var operatorUser = CreateUser(1, "editor", authVersion: 1);
        var targetUser = CreateUser(2, "promoted-admin", authVersion: 4);
        var operatorMfa = CreateEnabledMfa(1, secretCiphertext: "ENC:EDITOR", lastAcceptedTimestep: 200L);
        var targetMfa = CreateEnabledMfa(2, secretCiphertext: "ENC:TARGET", lastAcceptedTimestep: 50L);
        SetupUsers(operatorUser, targetUser);
        SetupUserMfas(operatorMfa, targetMfa);
        _secretProtector.Setup(p => p.Unprotect("ENC:EDITOR", 1)).Returns("RAW_EDITOR");
        _totpProvider.Setup(p => p.Verify("RAW_EDITOR", "777888", FixedNow, 200L))
            .Returns(TwoFactorVerificationResult.Matched(201L));
        SetupMfaExecuteUpdate(operatorMfa, targetMfa);

        _authorizationService.SetupSequence(a => a.CheckPermissionAsync(
                It.Is<PermissionCheckRequest>(r => r.UserId == 2 && r.Permission == Permission.AdministerSystem),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(() =>
            {
                permissionChecks.Add("permission");
                return PermissionCheckResult.Denied("not an admin yet");
            })
            .ReturnsAsync(() =>
            {
                permissionChecks.Add("permission");
                return PermissionCheckResult.Authorized();
            });
        _roleGivingTransaction.Setup(t => t.AcquireLockAsync(It.IsAny<CancellationToken>()))
            .Callback(() => permissionChecks.Add("role-lock"))
            .Returns(Task.CompletedTask);
        _authorizationService.Setup(a => a.EnsurePermissionAsync(
                It.Is<PermissionCheckRequest>(r => r.UserId == 1 && r.Permission == Permission.AdministerSystem),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new PermissionDeniedException(Permission.AdministerSystem, "operator is not an admin"));

        await Should.ThrowAsync<PermissionDeniedException>(() => _accountManagement.ResetUserMfaAsync(
            1,
            new ResetUserMfaCommand { UserId = 2, OperatorVerificationCode = "777888" }));

        targetUser.SignInVersion.ShouldBe(4);
        targetMfa.EnabledAt.ShouldNotBeNull();
        _authorizationService.Verify(a => a.CheckPermissionAsync(
            It.Is<PermissionCheckRequest>(r => r.UserId == 2 && r.Permission == Permission.AdministerSystem),
            It.IsAny<CancellationToken>()), Times.Exactly(2));
        _recoveryCodeStore.Verify(r => r.RevokeAllAsync(2, It.IsAny<CancellationToken>()), Times.Never);
        _eventService.Verify(e => e.RecordAsync(It.IsAny<RecordEventRequest>(), It.IsAny<CancellationToken>()), Times.Never);
        permissionChecks.ShouldBe(["permission", "role-lock", "permission"]);
    }

    [Fact]
    public async Task ResetUserMfa_OperatorNotEnrolled_ThrowsMfaNotEnrolledAndLeavesTargetUntouched()
    {
        var targetUser = CreateUser(2, "bob", authVersion: 4);
        var targetMfa = CreateEnabledMfa(2);
        SetupUsers(CreateUser(1, "admin"), targetUser);
        SetupUserMfas(targetMfa);

        await Should.ThrowAsync<MfaNotEnrolledException>(() => _accountManagement.ResetUserMfaAsync(
            operatorUserId: 1,
            new ResetUserMfaCommand { UserId = 2, OperatorVerificationCode = "777888" }));

        targetUser.SignInVersion.ShouldBe(4);
        targetMfa.EnabledAt.ShouldNotBeNull();
    }

    [Fact]
    public async Task ResetUserMfa_TargetNotFound_ThrowsUserNotFoundBeforeConsumingOperatorTotp()
    {
        var operatorMfa = CreateEnabledMfa(1, secretCiphertext: "ENC:ADMIN", lastAcceptedTimestep: 200L);
        SetupUsers(CreateUser(1, "admin"));
        SetupUserMfas(operatorMfa);

        await Should.ThrowAsync<UserNotFoundException>(() => _accountManagement.ResetUserMfaAsync(
            operatorUserId: 1,
            new ResetUserMfaCommand { UserId = 999, OperatorVerificationCode = "777888" }));

        _rateLimiter.Verify(r => r.EnsureAllowedAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _totpProvider.Verify(p => p.Verify(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<long?>()), Times.Never);
        VerifyMfaExecuteUpdateCalled(Times.Never());
    }

    [Fact]
    public async Task ResetUserMfa_TargetIsServiceAccount_ThrowsNotSupportedBeforeConsumingOperatorTotp()
    {
        var operatorMfa = CreateEnabledMfa(1, secretCiphertext: "ENC:ADMIN", lastAcceptedTimestep: 200L);
        SetupUsers(CreateUser(1, "admin"), CreateUser(2, "svc", isService: true));
        SetupUserMfas(operatorMfa);

        await Should.ThrowAsync<MfaNotSupportedForAccountException>(() => _accountManagement.ResetUserMfaAsync(
            operatorUserId: 1,
            new ResetUserMfaCommand { UserId = 2, OperatorVerificationCode = "777888" }));

        _rateLimiter.Verify(r => r.EnsureAllowedAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        _totpProvider.Verify(p => p.Verify(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateTimeOffset>(), It.IsAny<long?>()), Times.Never);
        VerifyMfaExecuteUpdateCalled(Times.Never());
    }

    [Fact]
    public async Task VerifyActiveFactorForSensitiveAction_ConcurrentReplay_RecordsFailureAndThrows()
    {
        var mfa = CreateEnabledMfa(1, lastAcceptedTimestep: 100L);
        SetupUserMfas(mfa);

        _secretProtector.Setup(p => p.Unprotect("ENC:ACTIVE", 1)).Returns("RAW_ACTIVE");
        _totpProvider.Setup(p => p.Verify("RAW_ACTIVE", "123456", FixedNow, 100L))
            .Returns(TwoFactorVerificationResult.Matched(101L));
        SetupMfaExecuteUpdate(CreateEnabledMfa(1, lastAcceptedTimestep: 101L));

        await Should.ThrowAsync<MfaVerificationFailedException>(() =>
            _factorVerification.ExecuteWithVerifiedActiveFactorAsync(1, "123456", _ => Task.CompletedTask));

        _rateLimiter.Verify(r => r.AcquireAttemptAsync("user:1", "198.51.100.10", It.IsAny<CancellationToken>()), Times.Once);
        _rateLimiter.Verify(r => r.ReleaseSuccessAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task VerifyActiveFactorForSensitiveAction_FactorReplacedAfterVerification_RejectsStaleProof()
    {
        var verifiedSnapshot = CreateEnabledMfa(1, secretCiphertext: "ENC:OLD", lastAcceptedTimestep: 100L);
        SetupUserMfas(verifiedSnapshot);

        _secretProtector.Setup(p => p.Unprotect("ENC:OLD", 1)).Returns("RAW_OLD");
        _totpProvider.Setup(p => p.Verify("RAW_OLD", "123456", FixedNow, 100L))
            .Returns(TwoFactorVerificationResult.Matched(101L));
        SetupMfaExecuteUpdate(CreateEnabledMfa(1, secretCiphertext: "ENC:NEW", lastAcceptedTimestep: null));

        var actionRan = false;
        await Should.ThrowAsync<MfaVerificationFailedException>(() =>
            _factorVerification.ExecuteWithVerifiedActiveFactorAsync(1, "123456", _ =>
            {
                actionRan = true;
                return Task.CompletedTask;
            }));

        actionRan.ShouldBeFalse();
        _rateLimiter.Verify(r => r.ReleaseSuccessAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task VerifyActiveFactorForSensitiveAction_NonTimestepFactorProvider_RejectsFactorReplacedAfterVerification()
    {
        var verifiedSnapshot = new UserAccountMfa
        {
            UserAccountId = 1,
            FactorType = "custom_otp",
            SecretCiphertext = "ENC:OLD",
            EnabledAt = FixedNow.AddDays(-1)
        };
        var replacement = new UserAccountMfa
        {
            UserAccountId = 1,
            FactorType = "custom_otp",
            SecretCiphertext = "ENC:NEW",
            EnabledAt = FixedNow
        };
        var customProvider = new Mock<ITwoFactorFactorProvider>();
        customProvider.SetupGet(p => p.FactorType).Returns("custom_otp");
        customProvider.Setup(p => p.Verify("RAW_OLD", "verified-token", FixedNow, null))
            .Returns(TwoFactorVerificationResult.Matched());
        _providerRegistry.Setup(r => r.GetRequired("custom_otp")).Returns(customProvider.Object);

        SetupUserMfas(verifiedSnapshot);
        _repository.Setup(r => r.FirstOrDefaultAsync(
                It.IsAny<Expression<Func<UserAccountMfa, bool>>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((Expression<Func<UserAccountMfa, bool>> predicate, CancellationToken _) =>
                predicate.Compile()(replacement) ? replacement : null);
        _secretProtector.Setup(p => p.Unprotect("ENC:OLD", 1)).Returns("RAW_OLD");

        var actionRan = false;
        await Should.ThrowAsync<MfaVerificationFailedException>(() =>
            _factorVerification.ExecuteWithVerifiedActiveFactorAsync(1, "verified-token", _ =>
            {
                actionRan = true;
                return Task.CompletedTask;
            }));

        actionRan.ShouldBeFalse();
        _rateLimiter.Verify(r => r.ReleaseSuccessAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    #endregion

    #region Purge & AccountService Integration

    [Fact]
    public async Task PurgeExpiredRecords_ReturnsSumOfPurgedChallengesRateLimitBucketsAndStalePendingEnrollments()
    {
        _challengeStore.Setup(s => s.PurgeExpiredAsync(It.IsAny<CancellationToken>())).ReturnsAsync(4);
        _rateLimiter.Setup(r => r.PurgeExpiredAsync(It.IsAny<CancellationToken>())).ReturnsAsync(9);
        _repository.Setup(r => r.ExecuteDeleteAsync(It.IsAny<Expression<Func<UserAccountMfa, bool>>>(), It.IsAny<CancellationToken>())).ReturnsAsync(2);

        var total = await _accountManagement.PurgeExpiredRecordsAsync();

        total.ShouldBe(15);
    }

    [Fact]
    public async Task ResetUserMfa_SignInVersionConcurrencyConflict_MapsToUserAccountConcurrentChangeException()
    {
        var operatorUser = CreateUser(1, "admin", authVersion: 1);
        var targetUser = CreateUser(2, "bob", authVersion: 4);
        var operatorMfa = CreateEnabledMfa(1, secretCiphertext: "ENC:ADMIN", lastAcceptedTimestep: 200L);
        var targetMfa = CreateEnabledMfa(2, secretCiphertext: "ENC:BOB", lastAcceptedTimestep: 50L);

        SetupUsers(operatorUser, targetUser);
        SetupUserMfas(operatorMfa, targetMfa);
        _secretProtector.Setup(p => p.Unprotect("ENC:ADMIN", 1)).Returns("RAW_ADMIN");
        _totpProvider.Setup(p => p.Verify("RAW_ADMIN", "777888", FixedNow, 200L))
            .Returns(TwoFactorVerificationResult.Matched(201L));
        SetupMfaExecuteUpdate(operatorMfa, targetMfa);
        _unitOfWork.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException("stale sign_in_version"));

        await Should.ThrowAsync<UserAccountConcurrentChangeException>(() =>
            _accountManagement.ResetUserMfaAsync(1, new ResetUserMfaCommand { UserId = 2, OperatorVerificationCode = "777888" }));

        _repository.Verify(r => r.ClearChangeTracker(), Times.Once);
    }

    [Fact]
    public async Task AccountService_Login_DelegatesToMfaServiceWhenInjected()
    {
        var user = CreateUser(1, "alice", password: "Password123!");
        SetupUsers(user);

        var mfaService = new Mock<IMfaLoginChallengeService>();
        var expected = new LoginResponseData { Stage = LoginStages.MfaRequired, FactorType = MfaFactorTypes.Totp, ChallengeToken = "c-1" };
        mfaService.Setup(m => m.EvaluatePostPasswordLoginAsync(user, It.IsAny<CancellationToken>())).ReturnsAsync(expected);

        var accountService = new AccountService(
            _repository.Object,
            _unitOfWork.Object,
            _userTokenService.Object,
            Mock.Of<ITeamDataProvider>(),
            Mock.Of<ICacheManager>(),
            mfaService.Object,
            Mock.Of<IMfaChallengeStore>());

        var result = await accountService.LoginAsync(new LoginRequest { UserName = "alice", Password = "Password123!" });

        result.ShouldBeSameAs(expected);
        _userTokenService.Verify(t => t.GenerateToken(It.IsAny<UserAccount>()), Times.Never);
    }

    [Fact]
    public async Task AccountService_ChangePasswordAndDisable_IncrementAuthVersionAndRevokeChallenges()
    {
        var user = CreateUser(2, "bob", password: "OldPassword1!", authVersion: 1);
        SetupUsers(user);
        _repository.Setup(r => r.Query<UserAccountApiKey>(It.IsAny<Expression<Func<UserAccountApiKey, bool>>>()))
            .Returns(Array.Empty<UserAccountApiKey>().AsQueryable().BuildMock());

        var challengeStore = new Mock<IMfaChallengeStore>();
        var accountService = new AccountService(
            _repository.Object,
            _unitOfWork.Object,
            _userTokenService.Object,
            Mock.Of<ITeamDataProvider>(),
            Mock.Of<ICacheManager>(),
            Mock.Of<IMfaLoginChallengeService>(),
            challengeStore.Object);

        await accountService.ChangePasswordAsync(2, "OldPassword1!", "NewPassword1!", isSelf: true);
        user.SignInVersion.ShouldBe(2);
        challengeStore.Verify(c => c.RevokeUserChallengesAsync(2, It.IsAny<CancellationToken>()), Times.Once);

        await accountService.UpdateUserStatusAsync(2, isDisabled: true, currentUserId: 1);
        user.SignInVersion.ShouldBe(3);
        challengeStore.Verify(c => c.RevokeUserChallengesAsync(2, It.IsAny<CancellationToken>()), Times.Exactly(2));

        await accountService.UpdateUserStatusAsync(2, isDisabled: false, currentUserId: 1);
        user.SignInVersion.ShouldBe(3);
        challengeStore.Verify(c => c.RevokeUserChallengesAsync(2, It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task ConfirmEnrollment_WhenRateLimitedAtAcquire_DoesNotBurnChallengeAttempt()
    {
        var user = CreateUser(1, "alice");
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.Enrollment, ExpiresAt = FixedNow.AddMinutes(5) };
        var pending = new UserAccountMfa { UserAccountId = 1, FactorType = MfaFactorTypes.Totp, PendingSecretCiphertext = "ENC:PENDING", PendingEnrollmentScope = $"challenge:{challenge.Id:N}", UpdatedAt = FixedNow };

        SetupUsers(user);
        SetupUserMfas(pending);
        _challengeStore.Setup(s => s.ValidateActiveAsync("tok", MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>())).ReturnsAsync(challenge);
        _rateLimiter.Setup(r => r.AcquireAttemptAsync("user:1", "198.51.100.10", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new MfaRateLimitedException(60));

        await Should.ThrowAsync<MfaRateLimitedException>(() => _enrollment.ConfirmEnrollmentAsync(new ConfirmMfaEnrollmentCommand
        {
            ChallengeToken = "tok",
            Code = "123456"
        }));

        _challengeStore.Verify(s => s.TryReserveAttemptAsync(It.IsAny<Guid>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task VerifyLoginChallenge_WhenChallengeReservationFails_RefundsRateLimitSlot()
    {
        var user = CreateUser(1, "alice");
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.LoginVerify, ExpiresAt = FixedNow.AddMinutes(5) };

        SetupUsers(user);
        SetupUserMfas(CreateEnabledMfa(1));
        _challengeStore.Setup(s => s.ValidateActiveAsync("tok", MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>())).ReturnsAsync(challenge);
        _challengeStore.Setup(s => s.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>())).ReturnsAsync(false);
        _challengeStore.Setup(s => s.GetByIdAsync(challenge.Id, It.IsAny<CancellationToken>())).ReturnsAsync(new MfaAuthChallenge
        {
            Id = challenge.Id,
            Purpose = MfaChallengePurposes.LoginVerify,
            ExpiresAt = FixedNow.AddMinutes(5),
            FailedAttempts = 5
        });

        await Should.ThrowAsync<MfaChallengeLockedException>(() => _loginChallenge.VerifyLoginChallengeAsync(new VerifyMfaChallengeCommand
        {
            ChallengeToken = "tok",
            Code = "123456"
        }));

        _rateLimiter.Verify(r => r.RefundAttemptAsync("user:1", "198.51.100.10", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task FactorVerification_WhenActionThrowsNonVerificationConflict_RefundsRateLimitSlot()
    {
        var mfa = CreateEnabledMfa(1);
        SetupUserMfas(mfa);
        SetupMfaExecuteUpdate(mfa);
        _secretProtector.Setup(p => p.Unprotect("ENC:ACTIVE", 1)).Returns("RAW");
        _totpProvider.Setup(p => p.Verify("RAW", "123456", FixedNow, null)).Returns(TwoFactorVerificationResult.Matched(100));

        await Should.ThrowAsync<MfaDisableForbiddenByPolicyException>(() =>
            _factorVerification.ExecuteWithVerifiedActiveFactorAsync(1, "123456", _ => Task.FromException(new MfaDisableForbiddenByPolicyException())));

        _rateLimiter.Verify(r => r.RefundAttemptAsync("user:1", "198.51.100.10", It.IsAny<CancellationToken>()), Times.Once);
        _rateLimiter.Verify(r => r.ReleaseSuccessAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task FactorVerification_WhenCodeIsInvalid_DoesNotRefundRateLimitSlot()
    {
        var mfa = CreateEnabledMfa(1);
        SetupUserMfas(mfa);
        _secretProtector.Setup(p => p.Unprotect("ENC:ACTIVE", 1)).Returns("RAW");
        _totpProvider.Setup(p => p.Verify("RAW", "000000", FixedNow, null)).Returns(TwoFactorVerificationResult.Invalid);

        await Should.ThrowAsync<MfaVerificationFailedException>(() =>
            _factorVerification.ExecuteWithVerifiedActiveFactorAsync(1, "000000", _ => Task.CompletedTask));

        _rateLimiter.Verify(r => r.RefundAttemptAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task CompletePasswordChangeChallenge_OversizedPassword_ThrowsArgumentException()
    {
        await Should.ThrowAsync<ArgumentException>(() => _loginChallenge.CompletePasswordChangeChallengeAsync(new CompletePasswordChangeChallengeCommand
        {
            ChallengeToken = "tok",
            NewPassword = new string('A', 1025)
        }));
    }

    [Fact]
    public void ProviderRegistry_Empty_HasNullDefaultAndThrowsOnGetRequired()
    {
        var empty = new TwoFactorFactorProviderRegistry([]);

        empty.SupportedFactorTypes.ShouldBeEmpty();
        empty.DefaultFactorType.ShouldBeNull();
        Should.Throw<MfaUnsupportedFactorException>(() => empty.GetRequired(null));
    }

    [Fact]
    public async Task RateLimiter_WithoutRelationalDatabase_ThrowsClearInvalidOperationException()
    {
        var keyProvider = new Mock<IMfaRateLimitKeyProvider>();
        keyProvider.Setup(k => k.GetKey()).Returns(new byte[32]);
        var limiter = new MfaRateLimiter(_repository.Object, _setting, keyProvider.Object, _time);

        await Should.ThrowAsync<InvalidOperationException>(() => limiter.AcquireAttemptAsync("user:1", "198.51.100.10"));
    }

    #endregion

    #region Helpers

    private UserAccount CreateUser(int id, string userName, string password = "Password123!", bool mustChangePassword = false, bool isDisabled = false, bool isService = false, bool isSystem = false, long authVersion = 0)
    {
        var user = new UserAccount
        {
            Id = id,
            UserName = userName,
            NormalizedUserName = userName.ToUpperInvariant(),
            DisplayName = userName,
            MustChangePassword = mustChangePassword,
            IsDisabled = isDisabled,
            IsService = isService,
            IsSystem = isSystem,
            SignInVersion = (int)authVersion
        };

        user.PasswordHash = _passwordHasher.HashPassword(user, password);

        return user;
    }

    private static UserAccountMfa CreateEnabledMfa(int userId, string secretCiphertext = "ENC:ACTIVE", long? lastAcceptedTimestep = null) => new()
    {
        UserAccountId = userId,
        FactorType = MfaFactorTypes.Totp,
        SecretCiphertext = secretCiphertext,
        EnabledAt = FixedNow.AddDays(-1),
        LastAcceptedTimestep = lastAcceptedTimestep,
        UpdatedAt = FixedNow.AddDays(-1)
    };

    private void SetupUsers(params UserAccount[] users)
    {
        _repository.Setup(r => r.FirstOrDefaultAsync(It.IsAny<Expression<Func<UserAccount, bool>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Expression<Func<UserAccount, bool>> predicate, CancellationToken _) => users.AsQueryable().FirstOrDefault(predicate));

        _repository.Setup(r => r.QueryNoTracking(It.IsAny<Expression<Func<UserAccount, bool>>>()))
            .Returns((Expression<Func<UserAccount, bool>> predicate) =>
                (predicate == null ? users.AsQueryable() : users.AsQueryable().Where(predicate)).BuildMock());
    }

    private void SetupUserMfas(params UserAccountMfa[] rows)
    {
        _repository.Setup(r => r.FirstOrDefaultAsync(It.IsAny<Expression<Func<UserAccountMfa, bool>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Expression<Func<UserAccountMfa, bool>> predicate, CancellationToken _) => rows.AsQueryable().FirstOrDefault(predicate));

        _repository.Setup(r => r.QueryNoTracking(It.IsAny<Expression<Func<UserAccountMfa, bool>>>()))
            .Returns((Expression<Func<UserAccountMfa, bool>> predicate) =>
                (predicate == null ? rows.AsQueryable() : rows.AsQueryable().Where(predicate)).BuildMock());
    }

    [Fact]
    public async Task EvaluatePostPasswordLogin_IncludedUserWhenGlobalOff_RequiresEnrollment()
    {
        var user = CreateUser(201, "included-user");
        SetupUsers(user);
        SetupAuthSettings(new AuthenticationSettings { RequireTwoFactor = false });
        SetupUserPolicies(new UserTwoFactorPolicy { UserAccountId = user.Id, PolicyMode = TwoFactorPolicyModes.Include });
        _challengeStore.Setup(s => s.CreateAsync(user.Id, MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssuedMfaChallenge(Guid.NewGuid(), "enroll-token", FixedNow.AddMinutes(5)));

        var response = await _loginChallenge.EvaluatePostPasswordLoginAsync(user);

        response.Stage.ShouldBe(LoginStages.EnrollmentRequired);
        response.ChallengeToken.ShouldBe("enroll-token");
        _secretProtector.Verify(p => p.EnsureMasterKeyReady(), Times.Once);
    }

    [Fact]
    public async Task EvaluatePostPasswordLogin_ExcludedUserWhenGlobalOn_BypassesForcedEnrollmentUnlessSelfEnrolled()
    {
        var user = CreateUser(202, "excluded-user");
        SetupUsers(user);
        SetupAuthSettings(new AuthenticationSettings { RequireTwoFactor = true });
        SetupUserPolicies(new UserTwoFactorPolicy { UserAccountId = user.Id, PolicyMode = TwoFactorPolicyModes.Exclude });

        // Not enrolled -> password-only login succeeds directly.
        var direct = await _loginChallenge.EvaluatePostPasswordLoginAsync(user);
        direct.Stage.ShouldBe(LoginStages.Authenticated);
        direct.AccessToken.ShouldBe("pwd-jwt");

        // Voluntarily enrolled -> still verifies own 2FA factor.
        SetupUserMfas(CreateEnabledMfa(user.Id));
        _challengeStore.Setup(s => s.CreateAsync(user.Id, MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IssuedMfaChallenge(Guid.NewGuid(), "verify-token", FixedNow.AddMinutes(5)));

        var verify = await _loginChallenge.EvaluatePostPasswordLoginAsync(user);
        verify.Stage.ShouldBe(LoginStages.MfaRequired);
        verify.ChallengeToken.ShouldBe("verify-token");
    }

    [Fact]
    public async Task GetMyStatusAndDisableSelf_RespectPerUserIncludeAndExcludeOverrides()
    {
        var includedUser = CreateUser(203, "included-self", password: "Password123!");
        var excludedUser = CreateUser(204, "excluded-self", password: "Password123!");
        SetupUsers(includedUser, excludedUser);
        SetupUserMfas(CreateEnabledMfa(includedUser.Id), CreateEnabledMfa(excludedUser.Id));
        SetupUserPolicies(
            new UserTwoFactorPolicy { UserAccountId = includedUser.Id, PolicyMode = TwoFactorPolicyModes.Include },
            new UserTwoFactorPolicy { UserAccountId = excludedUser.Id, PolicyMode = TwoFactorPolicyModes.Exclude });

        // Global OFF: included user is still required by policy and cannot disable self.
        SetupAuthSettings(new AuthenticationSettings { RequireTwoFactor = false });
        var includedStatus = await _accountManagement.GetMyStatusAsync(includedUser.Id);
        includedStatus.RequiredByPolicy.ShouldBeTrue();
        await Should.ThrowAsync<MfaDisableForbiddenByPolicyException>(() => _accountManagement.DisableSelfAsync(
            includedUser.Id,
            new DisableSelfMfaCommand { CurrentPassword = "Password123!", Code = "123456" }));

        // Global ON: excluded user is NOT required by policy and can disable their own voluntary 2FA.
        SetupAuthSettings(new AuthenticationSettings { RequireTwoFactor = true });
        var excludedStatus = await _accountManagement.GetMyStatusAsync(excludedUser.Id);
        excludedStatus.RequiredByPolicy.ShouldBeFalse();

        _secretProtector.Setup(p => p.Unprotect("ENC:ACTIVE", excludedUser.Id)).Returns("RAW");
        _totpProvider.Setup(p => p.Verify("RAW", "123456", FixedNow, null)).Returns(TwoFactorVerificationResult.Matched(100));
        SetupMfaExecuteUpdate(CreateEnabledMfa(excludedUser.Id));

        await _accountManagement.DisableSelfAsync(
            excludedUser.Id,
            new DisableSelfMfaCommand { CurrentPassword = "Password123!", Code = "123456" });

        _recoveryCodeStore.Verify(r => r.RevokeAllAsync(excludedUser.Id, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task StartEnrollment_DifferentChallenge_GeneratesFreshSecretInsteadOfReusingAttackerSecret()
    {
        var user = CreateUser(1, "alice");
        var attackerChallengeId = Guid.NewGuid();
        var victimChallenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.Enrollment };
        var attackerPending = new UserAccountMfa
        {
            UserAccountId = 1,
            FactorType = MfaFactorTypes.Totp,
            PendingSecretCiphertext = "ENC:ATTACKER",
            PendingEnrollmentScope = $"challenge:{attackerChallengeId:N}",
            UpdatedAt = FixedNow
        };
        SetupUsers(user);
        SetupUserMfas(attackerPending);
        SetupMfaExecuteUpdate(attackerPending);

        _challengeStore.Setup(s => s.ValidateActiveAsync("victim-tok", MfaChallengePurposes.Enrollment, It.IsAny<CancellationToken>()))
            .ReturnsAsync(victimChallenge);
        _totpProvider.Setup(p => p.CreateEnrollment("Squid", "alice"))
            .Returns(new TwoFactorEnrollmentMaterial("VICTIM_RAW", "MANUAL_VICTIM", "otpauth://totp/Squid:alice?secret=VICTIM_RAW"));
        _secretProtector.Setup(p => p.Protect("VICTIM_RAW", 1)).Returns("ENC:VICTIM");

        var setup = await _enrollment.StartEnrollmentAsync(new StartMfaEnrollmentCommand { ChallengeToken = "victim-tok", FactorType = MfaFactorTypes.Totp });

        setup.ManualEntryKey.ShouldBe("MANUAL_VICTIM");
        _totpProvider.Verify(p => p.CreateEnrollment("Squid", "alice"), Times.Once);
        _secretProtector.Verify(p => p.Unprotect("ENC:ATTACKER", It.IsAny<int>()), Times.Never);

        // Confirming with the victim challenge while DB still holds attacker's scope must fail cleanly.
        await Should.ThrowAsync<MfaChallengeInvalidException>(() => _enrollment.ConfirmEnrollmentAsync(
            new ConfirmMfaEnrollmentCommand { ChallengeToken = "victim-tok", Code = "123456" }));
    }

    [Fact]
    public async Task StartSelfEnrollment_DifferentJwtSession_GeneratesFreshSecret()
    {
        var user = CreateUser(1, "alice");
        var existingFromOtherSession = new UserAccountMfa
        {
            UserAccountId = 1,
            FactorType = MfaFactorTypes.Totp,
            PendingSecretCiphertext = "ENC:SESSION_A",
            PendingEnrollmentScope = "session:jti-session-a",
            UpdatedAt = FixedNow
        };
        SetupUsers(user);
        SetupUserMfas(existingFromOtherSession);
        SetupMfaExecuteUpdate(existingFromOtherSession);

        var httpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Jti, "jti-session-b")], "Bearer"))
        };
        var httpAccessor = new Microsoft.AspNetCore.Http.HttpContextAccessor { HttpContext = httpContext };
        var sessionBoundEnrollment = new MfaEnrollmentService(
            _repository.Object,
            _unitOfWork.Object,
            _userTokenService.Object,
            _providerRegistry.Object,
            _secretProtector.Object,
            _challengeStore.Object,
            _recoveryCodeStore.Object,
            _rateLimiter.Object,
            _clientIpResolver.Object,
            _eventService.Object,
            _setting,
            _time,
            httpAccessor);

        _totpProvider.Setup(p => p.CreateEnrollment("Squid", "alice"))
            .Returns(new TwoFactorEnrollmentMaterial("SESSION_B_RAW", "MANUAL_B", "otpauth://totp/Squid:alice?secret=SESSION_B_RAW"));
        _secretProtector.Setup(p => p.Protect("SESSION_B_RAW", 1)).Returns("ENC:SESSION_B");

        var setup = await sessionBoundEnrollment.StartSelfEnrollmentAsync(
            1, new StartSelfMfaEnrollmentCommand { CurrentPassword = "Password123!", FactorType = MfaFactorTypes.Totp });

        setup.ManualEntryKey.ShouldBe("MANUAL_B");
        _totpProvider.Verify(p => p.CreateEnrollment("Squid", "alice"), Times.Once);
        _rateLimiter.Verify(r => r.RefundAttemptAsync("user:1", "198.51.100.10", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task VerifyLoginChallenge_WhenFailureTriggersAccountBlock_EmitsLockoutAuditEvent()
    {
        var user = CreateUser(1, "alice");
        var mfa = CreateEnabledMfa(1);
        var challenge = new MfaAuthChallenge { Id = Guid.NewGuid(), UserAccountId = 1, Purpose = MfaChallengePurposes.LoginVerify };
        SetupUsers(user);
        SetupUserMfas(mfa);

        _challengeStore.Setup(s => s.ValidateActiveAsync("verify-tok", MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>())).ReturnsAsync(challenge);
        _challengeStore.Setup(s => s.TryReserveAttemptAsync(challenge.Id, MfaChallengePurposes.LoginVerify, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        _secretProtector.Setup(p => p.Unprotect("ENC:ACTIVE", 1)).Returns("RAW_ACTIVE");
        _totpProvider.Setup(p => p.Verify("RAW_ACTIVE", "000000", FixedNow, null)).Returns(TwoFactorVerificationResult.Invalid);
        _rateLimiter.Setup(r => r.GetAccountBlockStateAsync("user:1", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new MfaAccountBlockState(FixedNow.AddMinutes(10), ConsecutiveBlocks: 2));

        RecordEventRequest recorded = null;
        _eventService.Setup(e => e.RecordAsync(It.IsAny<RecordEventRequest>(), It.IsAny<CancellationToken>()))
            .Callback<RecordEventRequest, CancellationToken>((req, _) => recorded = req)
            .Returns(Task.CompletedTask);

        await Should.ThrowAsync<MfaVerificationFailedException>(() => _loginChallenge.VerifyLoginChallengeAsync(
            new VerifyMfaChallengeCommand { ChallengeToken = "verify-tok", Code = "000000" }));

        recorded.ShouldNotBeNull();
        recorded.Category.ShouldBe(EventCategory.UserTwoFactorRateLimited);
        recorded.DocumentId.ShouldBe(1);
        var refs = recorded.References.ShouldBeOfType<DocumentEventReferences>();
        refs.Changes.ShouldContain(c => c.Field == "ConsecutiveBlocks" && c.NewValue == "2");
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    private void SetupAuthSettings(AuthenticationSettings settings)
    {
        var rows = settings == null ? Array.Empty<AuthenticationSettings>() : new[] { settings };

        _repository.Setup(r => r.QueryNoTracking(It.IsAny<Expression<Func<AuthenticationSettings, bool>>>()))
            .Returns((Expression<Func<AuthenticationSettings, bool>> predicate) =>
                (predicate == null ? rows.AsQueryable() : rows.AsQueryable().Where(predicate)).BuildMock());
    }

    private void SetupUserPolicies(params UserTwoFactorPolicy[] rows)
    {
        _repository.Setup(r => r.QueryNoTracking(It.IsAny<Expression<Func<UserTwoFactorPolicy, bool>>>()))
            .Returns((Expression<Func<UserTwoFactorPolicy, bool>> predicate) =>
                (predicate == null ? rows.AsQueryable() : rows.AsQueryable().Where(predicate)).BuildMock());
    }

    private void SetupMfaExecuteUpdate(params UserAccountMfa[] rowsAtWrite)
    {
        _repository.Setup(r => r.ExecuteUpdateAsync(
                It.IsAny<Expression<Func<UserAccountMfa, bool>>>(),
                It.IsAny<Expression<Func<SetPropertyCalls<UserAccountMfa>, SetPropertyCalls<UserAccountMfa>>>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((Expression<Func<UserAccountMfa, bool>> predicate,
                Expression<Func<SetPropertyCalls<UserAccountMfa>, SetPropertyCalls<UserAccountMfa>>> _, CancellationToken _) =>
                rowsAtWrite.Count(predicate.Compile()));
    }

    private void VerifyMfaExecuteUpdateCalled(Times times)
    {
        _repository.Verify(r => r.ExecuteUpdateAsync(
                It.IsAny<Expression<Func<UserAccountMfa, bool>>>(),
                It.IsAny<Expression<Func<SetPropertyCalls<UserAccountMfa>, SetPropertyCalls<UserAccountMfa>>>>(),
                It.IsAny<CancellationToken>()),
            times);
    }

    #endregion
}
