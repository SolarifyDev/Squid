using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Account;
using Squid.Core.Services.Account.ApiKeys;
using Squid.Core.Services.Account.Exceptions;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Plans;
using Squid.Message.Constants;
using Squid.Message.Enums.Account;
using Squid.Message.Models.Account;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.Authentication.TwoFactor;
using Squid.Core.Services.Caching;
using Squid.Core.Services.Teams;
using Squid.Message.Commands.Account;
using Squid.Message.Requests.Account;
using Squid.UnitTests.Services.Account.ApiKeys;

namespace Squid.UnitTests.Services.Account;

public class AccountServiceTests
{
    private readonly Mock<IRepository> _repository = new();
    private readonly Mock<IUnitOfWork> _unitOfWork = new();
    private readonly Mock<IUserTokenService> _tokenService = new();
    private readonly Mock<ITeamDataProvider> _teamDataProvider = new();
    private readonly Mock<ICacheManager> _cacheManager = new();
    private readonly Mock<IMfaLoginChallengeService> _mfaService = new();
    private readonly Mock<IMfaChallengeStore> _challengeStore = new();
    private readonly Mock<IMfaRateLimiter> _mfaRateLimiter = new();
    private readonly AccountService _sut;
    private readonly PasswordHasher<UserAccount> _passwordHasher = new();

    public AccountServiceTests()
    {
        _mfaService.Setup(m => m.EvaluatePostPasswordLoginAsync(It.IsAny<UserAccount>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((UserAccount user, CancellationToken _) =>
            {
                var token = _tokenService.Object.GenerateToken(user);
                return new LoginResponseData
                {
                    Stage = LoginStages.Authenticated,
                    AccessToken = token.AccessToken,
                    ExpiresAtUtc = token.ExpiresAtUtc,
                    MustChangePassword = user.MustChangePassword
                };
            });

        _sut = new AccountService(_repository.Object, _unitOfWork.Object, _tokenService.Object, _teamDataProvider.Object,
            _cacheManager.Object, _mfaService.Object, _challengeStore.Object, _mfaRateLimiter.Object);
    }

    #region CreateUser

    [Fact]
    public async Task CreateUser_AddsUserToEveryoneTeam()
    {
        _repository.Setup(r => r.AnyAsync<UserAccount>(It.IsAny<Expression<Func<UserAccount, bool>>>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var everyoneTeam = new Team { Id = 10, Name = "Everyone", SpaceId = 0 };
        _teamDataProvider.Setup(p => p.GetAllBySpaceAsync(0, It.IsAny<CancellationToken>())).ReturnsAsync(new List<Team> { everyoneTeam });

        await _sut.CreateUserAsync(new CreateUserCommand { UserName = "testuser", Password = "Test@123456" });

        _teamDataProvider.Verify(p => p.AddMemberAsync(It.Is<TeamMember>(m => m.TeamId == 10), true, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CreateUser_NoEveryoneTeam_DoesNotThrow()
    {
        _repository.Setup(r => r.AnyAsync<UserAccount>(It.IsAny<Expression<Func<UserAccount, bool>>>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

        _teamDataProvider.Setup(p => p.GetAllBySpaceAsync(0, It.IsAny<CancellationToken>())).ReturnsAsync(new List<Team>());

        var result = await _sut.CreateUserAsync(new CreateUserCommand { UserName = "testuser", Password = "Test@123456" });

        result.IsSucceeded.ShouldBeTrue();
        _teamDataProvider.Verify(p => p.AddMemberAsync(It.IsAny<TeamMember>(), true, It.IsAny<CancellationToken>()), Times.Never);
    }

    #endregion

    #region ChangePassword

    [Fact]
    public async Task ChangePassword_WrongCurrentPassword_Throws()
    {
        var user = CreateUserWithPassword("OldPass123");
        SetupFindUser(user);

        var ex = await Should.ThrowAsync<UnauthorizedAccessException>(
            () => _sut.ChangePasswordAsync(user.Id, "WrongPassword", "NewPass123", isSelf: true));

        ex.Message.ShouldContain("Current password is incorrect");
    }

    [Fact]
    public async Task ChangePassword_ValidPassword_UpdatesHash()
    {
        var user = CreateUserWithPassword("OldPass123");
        SetupFindUser(user);

        await _sut.ChangePasswordAsync(user.Id, "OldPass123", "NewPass123", isSelf: true);

        _repository.Verify(r => r.UpdateAsync(It.Is<UserAccount>(u => u.Id == user.Id), It.IsAny<CancellationToken>()), Times.Once);
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData("")]
    [InlineData("12345")]
    [InlineData(null)]
    public async Task ChangePassword_NewPasswordTooShort_Throws(string? newPassword)
    {
        var ex = await Should.ThrowAsync<ArgumentException>(
            () => _sut.ChangePasswordAsync(1, "OldPass123", newPassword!, isSelf: true));

        ex.Message.ShouldContain("at least 6 characters");
    }

    [Fact]
    public async Task ChangePassword_Success_ClearsMustChangePassword()
    {
        var user = CreateUserWithPassword("OldPass123");
        user.MustChangePassword = true;
        SetupFindUser(user);

        await _sut.ChangePasswordAsync(user.Id, "OldPass123", "NewPass123", isSelf: true);

        user.MustChangePassword.ShouldBeFalse();
    }

    [Fact]
    public async Task ChangePassword_UserNotFound_Throws()
    {
        _repository.Setup(r => r.FirstOrDefaultAsync<UserAccount>(It.IsAny<Expression<Func<UserAccount, bool>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((UserAccount?)null);

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => _sut.ChangePasswordAsync(999, "OldPass123", "NewPass123", isSelf: true));

        ex.Message.ShouldContain("not found");
    }

    [Fact]
    public async Task ChangePassword_AdminReset_SetsMustChangePassword()
    {
        var user = CreateUserWithPassword("OldPass123");
        user.MustChangePassword = false;
        SetupFindUser(user);

        await _sut.ChangePasswordAsync(user.Id, null, "ResetPass123", isSelf: false);

        user.MustChangePassword.ShouldBeTrue();
        _repository.Verify(r => r.UpdateAsync(It.Is<UserAccount>(u => u.Id == user.Id), It.IsAny<CancellationToken>()), Times.Once);
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ChangePassword_AdminReset_SkipsCurrentPasswordVerification()
    {
        var user = CreateUserWithPassword("OldPass123");
        SetupFindUser(user);

        // null currentPassword should not throw — admin reset skips verification
        await _sut.ChangePasswordAsync(user.Id, null, "ResetPass123", isSelf: false);

        _repository.Verify(r => r.UpdateAsync(It.Is<UserAccount>(u => u.Id == user.Id), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Login_SystemUser_ThrowsUnauthorized()
    {
        var systemUser = CreateUserWithPassword("SystemPass123");
        systemUser.IsSystem = true;
        SetupFindUser(systemUser);

        await Should.ThrowAsync<UnauthorizedAccessException>(() => _sut.LoginAsync(new LoginRequest
        {
            UserName = systemUser.UserName,
            Password = "SystemPass123"
        }));
    }

    [Theory]
    [InlineData(true)]     // their own change
    [InlineData(false)]    // an administrator's reset
    public async Task ChangePassword_EndsTheSignInsMadeBeforeIt(bool isSelf)
    {
        var user = CreateUserWithPassword("OldPass123");
        user.SignInVersion = 4;
        SetupFindUser(user);

        await _sut.ChangePasswordAsync(user.Id, "OldPass123", "NewPass123", isSelf);

        user.SignInVersion.ShouldBe(5);
        _challengeStore.Verify(s => s.RevokeUserChallengesAsync(user.Id, It.IsAny<CancellationToken>()), Times.Once);
        _mfaRateLimiter.Verify(
            r => r.ResetAccountAsync(MfaServiceSupport.AccountSubject(user.Id), It.IsAny<CancellationToken>()),
            isSelf ? Times.Never() : Times.Once());
    }

    [Fact]
    public async Task ChangePassword_Self_ReturnsASignInOfTheNewVersion()
    {
        var user = CreateUserWithPassword("OldPass123");
        var expiresAtUtc = new DateTime(2026, 12, 23, 0, 0, 0, DateTimeKind.Utc);
        user.SignInVersion = 4;
        SetupFindUser(user);
        _tokenService.Setup(t => t.GenerateToken(It.Is<UserAccount>(u => u.Id == user.Id && u.SignInVersion == 5))).Returns(("renewed", expiresAtUtc));

        var signIn = await _sut.ChangePasswordAsync(user.Id, "OldPass123", "NewPass123", isSelf: true);

        signIn.AccessToken.ShouldBe("renewed");
        signIn.ExpiresAtUtc.ShouldBe(expiresAtUtc);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangePassword_SelfWithVerifiedMfa_PreservesMfaClaimsOnlyWhenFactorIsActive(bool hasActiveMfa)
    {
        var user = CreateUserWithPassword("OldPass123");
        var expiresAtUtc = new DateTime(2026, 12, 23, 0, 0, 0, DateTimeKind.Utc);
        var verifiedMfa = new VerifiedMfaSession(MfaFactorTypes.Totp, new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero));
        user.SignInVersion = 4;
        SetupFindUser(user);
        _repository.Setup(r => r.AnyAsync(It.IsAny<Expression<Func<UserAccountMfa, bool>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(hasActiveMfa);
        _tokenService.Setup(t => t.GenerateToken(It.Is<UserAccount>(u => u.Id == user.Id && u.SignInVersion == 5)))
            .Returns(("plain-renewed", expiresAtUtc));
        _tokenService.Setup(t => t.GenerateMfaToken(It.Is<UserAccount>(u => u.Id == user.Id && u.SignInVersion == 5), verifiedMfa))
            .Returns(("mfa-renewed", expiresAtUtc));

        var signIn = await _sut.ChangePasswordAsync(user.Id, "OldPass123", "NewPass123", isSelf: true, verifiedMfa);

        signIn.AccessToken.ShouldBe(hasActiveMfa ? "mfa-renewed" : "plain-renewed");
        _tokenService.Verify(t => t.GenerateMfaToken(It.IsAny<UserAccount>(), verifiedMfa), hasActiveMfa ? Times.Once() : Times.Never());
        _tokenService.Verify(t => t.GenerateToken(It.IsAny<UserAccount>()), hasActiveMfa ? Times.Never() : Times.Once());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ChangePassword_ReplacementSignInFails_DoesNotCommitAndDetachesAccount(bool failMfaLookup)
    {
        var user = CreateUserWithPassword("OldPass123");
        SetupFindUser(user);
        using var context = new DbContext(new DbContextOptionsBuilder().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var transaction = new Mock<IDbContextTransaction>();
        var database = new Mock<DatabaseFacade>(context);
        database.Setup(d => d.BeginTransactionAsync(It.IsAny<CancellationToken>())).ReturnsAsync(transaction.Object);
        _repository.SetupGet(r => r.Database).Returns(database.Object);

        var verifiedMfa = new VerifiedMfaSession(MfaFactorTypes.Totp, DateTimeOffset.UtcNow);
        var failure = new InvalidOperationException("Could not prepare the replacement sign-in");
        var lookup = _repository.Setup(r => r.AnyAsync(It.IsAny<Expression<Func<UserAccountMfa, bool>>>(), It.IsAny<CancellationToken>()));
        if (failMfaLookup)
            lookup.ThrowsAsync(failure);
        else
        {
            lookup.ReturnsAsync(true);
            _tokenService.Setup(t => t.GenerateMfaToken(user, verifiedMfa)).Throws(failure);
        }

        var error = await Should.ThrowAsync<InvalidOperationException>(() =>
            _sut.ChangePasswordAsync(user.Id, "OldPass123", "NewPass123", isSelf: true, verifiedMfa));

        error.ShouldBeSameAs(failure);
        transaction.Verify(t => t.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
        transaction.Verify(t => t.DisposeAsync(), Times.Once);
        _repository.Verify(r => r.Detach(user), Times.Once);
    }

    [Fact]
    public async Task ChangePassword_AdminReset_ReturnsNoSignIn()
    {
        var user = CreateUserWithPassword("OldPass123");
        SetupFindUser(user);

        var signIn = await _sut.ChangePasswordAsync(user.Id, null, "ResetPass123", isSelf: false);

        signIn.ShouldBeNull();
        _tokenService.Verify(t => t.GenerateToken(It.IsAny<UserAccount>()), Times.Never);
    }

    public enum Saving { ANewPassword, ANewStatus, ThePasswordAgainAtSignIn }

    [Theory]
    [InlineData(Saving.ANewPassword)]
    [InlineData(Saving.ANewStatus)]
    [InlineData(Saving.ThePasswordAgainAtSignIn)]
    public async Task AChangeThatLosesToAnotherOne_SaysSoPlainly_AndLeavesNothingToSaveLater(Saving saving)
    {
        var user = CreateUserWithPassword("OldPass123");
        user.PasswordHash = AsAnOlderVersionStoredIt(user, "OldPass123");
        SetupFindUser(user);
        _unitOfWork.Setup(u => u.SaveChangesAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new DbUpdateConcurrencyException("The database operation was expected to affect 1 row(s), but actually affected 0 row(s)"));

        var ex = await Should.ThrowAsync<UserAccountConcurrentChangeException>(() => SaveAsync(saving, user));

        ex.UserId.ShouldBe(user.Id);
        ex.Message.ShouldBe("This account was changed at the same time from somewhere else. Try again.");
        ex.InnerException.ShouldBeNull("the error answer appends the inner message, which would be the database's");
        PlanIssues.Single(ex).Code.ShouldBe(PlanIssueCodes.Conflict, "an agent that disables a user through a plan is told what kind of refusal it is");
        _repository.Verify(r => r.Detach(user), Times.Once);
        _challengeStore.Verify(s => s.RevokeUserChallengesAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(Saving.ANewPassword)]
    [InlineData(Saving.ANewStatus)]
    public async Task ChallengeRevocationFails_DetachesAccountAndSkipsSignInAndCacheInvalidation(Saving saving)
    {
        var user = CreateUserWithPassword("OldPass123");
        SetupFindUser(user);
        var failure = new InvalidOperationException("Challenge revocation failed");
        _challengeStore.Setup(s => s.RevokeUserChallengesAsync(user.Id, It.IsAny<CancellationToken>())).ThrowsAsync(failure);

        var error = await Should.ThrowAsync<InvalidOperationException>(() => SaveAsync(saving, user));

        error.ShouldBeSameAs(failure);
        _repository.Verify(r => r.Detach(user), Times.Once);
        _tokenService.Verify(t => t.GenerateToken(It.IsAny<UserAccount>()), Times.Never);
        _repository.Verify(r => r.Query<UserAccountApiKey>(It.IsAny<Expression<Func<UserAccountApiKey, bool>>>()), Times.Never);
    }

    #endregion

    #region UpdateUserStatus (Disable/Enable)

    [Fact]
    public async Task DisableUser_DisableSelf_Throws()
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => _sut.UpdateUserStatusAsync(userId: 1, isDisabled: true, currentUserId: 1));

        ex.Message.ShouldContain("Cannot disable your own account");
    }

    [Fact]
    public async Task DisableUser_DisableSystemUser_Throws()
    {
        var user = new UserAccount { Id = 2, IsSystem = true, UserName = "system" };
        SetupFindUser(user);

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => _sut.UpdateUserStatusAsync(userId: 2, isDisabled: true, currentUserId: 1));

        ex.Message.ShouldContain("Cannot disable a system user");
    }

    [Fact]
    public async Task DisableUser_ClearsApiKeyCache()
    {
        var user = new UserAccount { Id = 2, IsSystem = false, UserName = "bob" };
        SetupFindUser(user);

        var keys = new List<UserAccountApiKey>
        {
            new() { Id = 1, UserAccountId = 2, ApiKey = "key-abc-123", KeyHash = ApiKeyMaterial.Hash("key-abc-123"), IsDisabled = false },
            new() { Id = 2, UserAccountId = 2, ApiKey = "key-def-456", KeyHash = ApiKeyMaterial.Hash("key-def-456"), IsDisabled = false },
        };
        _repository.Setup(r => r.Query<UserAccountApiKey>(It.IsAny<Expression<Func<UserAccountApiKey, bool>>>()))
            .Returns(keys.AsQueryable().BuildMock());

        await _sut.UpdateUserStatusAsync(userId: 2, isDisabled: true, currentUserId: 1);

        _cacheManager.Verify(c => c.RemoveAsync(ApiKeyCacheKeys.ForRawKey("key-abc-123"), It.IsAny<ICachingSetting>(), It.IsAny<CancellationToken>()), Times.Once);
        _cacheManager.Verify(c => c.RemoveAsync(ApiKeyCacheKeys.ForRawKey("key-def-456"), It.IsAny<ICachingSetting>(), It.IsAny<CancellationToken>()), Times.Once);
        _cacheManager.Verify(c => c.RemoveAsync("auth:apikey:user:key-abc-123", It.IsAny<ICachingSetting>(), It.IsAny<CancellationToken>()), Times.Once, failMessage: "replicas on the previous release cache under the raw key; their entry must go too");
        _cacheManager.Verify(c => c.RemoveAsync("auth:apikey:user:key-def-456", It.IsAny<ICachingSetting>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task EnableUser_DoesNotClearApiKeyCache()
    {
        var user = new UserAccount { Id = 2, IsSystem = false, UserName = "bob", IsDisabled = true };
        SetupFindUser(user);

        await _sut.UpdateUserStatusAsync(userId: 2, isDisabled: false, currentUserId: 1);

        _cacheManager.Verify(c => c.RemoveAsync(It.IsAny<string>(), It.IsAny<ICachingSetting>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true, 5)]     // disabling ends the sign-ins the account has
    [InlineData(false, 4)]    // enabling leaves the version alone, so it revives none
    public async Task UpdateUserStatus_OnlyDisablingEndsTheSignIns(bool isDisabled, int expectedVersion)
    {
        var user = new UserAccount { Id = 2, UserName = "bob", SignInVersion = 4 };
        SetupFindUser(user);
        _repository.Setup(r => r.Query<UserAccountApiKey>(It.IsAny<Expression<Func<UserAccountApiKey, bool>>>())).Returns(new List<UserAccountApiKey>().AsQueryable().BuildMock());

        await _sut.UpdateUserStatusAsync(userId: 2, isDisabled, currentUserId: 1);

        user.SignInVersion.ShouldBe(expectedVersion);
    }

    [Fact]
    public async Task DisableUser_UserNotFound_Throws()
    {
        _repository.Setup(r => r.FirstOrDefaultAsync<UserAccount>(It.IsAny<Expression<Func<UserAccount, bool>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((UserAccount?)null);

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => _sut.UpdateUserStatusAsync(userId: 999, isDisabled: true, currentUserId: 1));

        ex.Message.ShouldContain("not found");
    }

    #endregion

    #region ApiKey CRUD

    [Fact]
    public async Task CreateApiKey_ReturnsPlaintextKey()
    {
        var result = await _sut.CreateApiKeyAsync(userId: 1, description: "CI pipeline");

        result.ApiKey.ShouldNotBeNullOrWhiteSpace();
        result.ApiKey.Length.ShouldBeGreaterThan(8);
        result.Description.ShouldBe("CI pipeline");
        _repository.Verify(r => r.InsertAsync(It.Is<UserAccountApiKey>(k => k.UserAccountId == 1 && !k.IsDisabled), It.IsAny<CancellationToken>()), Times.Once);
        _unitOfWork.Verify(u => u.SaveChangesAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task CreateApiKey_GeneratesUniqueKeys()
    {
        var result1 = await _sut.CreateApiKeyAsync(userId: 1, description: "key1");
        var result2 = await _sut.CreateApiKeyAsync(userId: 1, description: "key2");

        result1.ApiKey.ShouldNotBe(result2.ApiKey);
    }

    [Fact]
    public async Task FindApiKeyByDescription_ExistingActiveKey_ReturnsApiKeyWithSecret()
    {
        var existing = new UserAccountApiKey
        {
            Id = 42, UserAccountId = 1, ApiKey = "raw-secret-value", Description = "test-key", IsDisabled = false, CreatedDate = DateTimeOffset.UtcNow
        };
        _repository.Setup(r => r.FirstOrDefaultAsync<UserAccountApiKey>(It.IsAny<Expression<Func<UserAccountApiKey, bool>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(existing);

        var result = await _sut.FindApiKeyByDescriptionAsync(userId: 1, description: "test-key");

        result.ShouldNotBeNull();
        result.Id.ShouldBe(42);
        result.ApiKey.ShouldBe("raw-secret-value",
            customMessage: "FindApiKeyByDescriptionAsync MUST return the raw key value -- callers like the " +
                          "install-script generator embed it in the generated PowerShell snippet. " +
                          "Returning a masked value here would silently produce useless install scripts.");
        result.Description.ShouldBe("test-key");
    }

    [Fact]
    public async Task FindApiKeyByDescription_NotFound_ReturnsNull()
    {
        _repository.Setup(r => r.FirstOrDefaultAsync<UserAccountApiKey>(It.IsAny<Expression<Func<UserAccountApiKey, bool>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((UserAccountApiKey?)null);

        var result = await _sut.FindApiKeyByDescriptionAsync(userId: 1, description: "missing");

        result.ShouldBeNull();
    }

    [Fact]
    public async Task DeleteApiKey_DisablesAndClearsCache()
    {
        var apiKey = new UserAccountApiKey { Id = 5, UserAccountId = 1, ApiKey = "raw-key-value", KeyHash = ApiKeyMaterial.Hash("raw-key-value"), IsDisabled = false };
        _repository.Setup(r => r.FirstOrDefaultAsync<UserAccountApiKey>(It.IsAny<Expression<Func<UserAccountApiKey, bool>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(apiKey);

        await _sut.DeleteApiKeyAsync(apiKeyId: 5, currentUserId: 1);

        apiKey.IsDisabled.ShouldBeTrue();
        _repository.Verify(r => r.UpdateAsync(It.Is<UserAccountApiKey>(k => k.Id == 5 && k.IsDisabled), It.IsAny<CancellationToken>()), Times.Once);
        _cacheManager.Verify(c => c.RemoveAsync(ApiKeyCacheKeys.ForRawKey("raw-key-value"), It.IsAny<ICachingSetting>(), It.IsAny<CancellationToken>()), Times.Once);
        _cacheManager.Verify(c => c.RemoveAsync("auth:apikey:user:raw-key-value", It.IsAny<ICachingSetting>(), It.IsAny<CancellationToken>()), Times.Once, failMessage: "a replica on the previous release must not keep serving a deleted key from its cache");
    }

    [Fact]
    public async Task DeleteApiKey_HashedUserKey_EvictsOnlyTheHashKeys()
    {
        var raw = ApiKeyMaterial.Generate();
        var hash = ApiKeyMaterial.Hash(raw);
        var apiKey = new UserAccountApiKey { Id = 6, UserAccountId = 1, ApiKey = ApiKeyMaterial.StoredValue(raw, hash, ApiKeyKind.User), KeyHash = hash };
        _repository.Setup(r => r.FirstOrDefaultAsync<UserAccountApiKey>(It.IsAny<Expression<Func<UserAccountApiKey, bool>>>(), It.IsAny<CancellationToken>())).ReturnsAsync(apiKey);

        await _sut.DeleteApiKeyAsync(apiKeyId: 6, currentUserId: 1);

        _cacheManager.Verify(c => c.RemoveAsync(ApiKeyCacheKeys.For(hash), It.IsAny<ICachingSetting>(), It.IsAny<CancellationToken>()), Times.Once);
        _cacheManager.Verify(c => c.RemoveAsync(ApiKeyCacheKeys.PreviousHashFor(hash), It.IsAny<ICachingSetting>(), It.IsAny<CancellationToken>()), Times.Once);
        _cacheManager.Verify(c => c.RemoveAsync(It.IsAny<string>(), It.IsAny<ICachingSetting>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task DeleteApiKey_NotFound_Throws()
    {
        _repository.Setup(r => r.FirstOrDefaultAsync<UserAccountApiKey>(It.IsAny<Expression<Func<UserAccountApiKey, bool>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((UserAccountApiKey?)null);

        var ex = await Should.ThrowAsync<InvalidOperationException>(
            () => _sut.DeleteApiKeyAsync(apiKeyId: 999, currentUserId: 1));

        ex.Message.ShouldContain("not found");
    }

    [Theory]
    [InlineData(1, ApiKeyKind.User, true)]        // the caller's own key
    [InlineData(2, ApiKeyKind.User, false)]       // another user's key: answered as if it did not exist
    [InlineData(1, ApiKeyKind.Bootstrap, false)]  // a bootstrap key, even the caller's: only its rotate endpoint replaces it
    public async Task DeleteApiKey_RevokesOnlyTheCallersOwnNonBootstrapKey_OtherwiseAnswersLikeAMissingId(int ownerId, ApiKeyKind kind, bool expectedRevoked)
    {
        var key = new UserAccountApiKey { Id = 5, UserAccountId = ownerId, Kind = kind, ApiKey = "raw-key-value", KeyHash = ApiKeyMaterial.Hash("raw-key-value") };
        _repository.Setup(r => r.FirstOrDefaultAsync(It.IsAny<Expression<Func<UserAccountApiKey, bool>>>(), It.IsAny<CancellationToken>())).ReturnsAsync((Expression<Func<UserAccountApiKey, bool>> p, CancellationToken _) => new[] { key }.AsQueryable().FirstOrDefault(p));

        var missing = await Should.ThrowAsync<InvalidOperationException>(() => _sut.DeleteApiKeyAsync(apiKeyId: 6, currentUserId: 1));
        var outcome = await Record.ExceptionAsync(() => _sut.DeleteApiKeyAsync(apiKeyId: 5, currentUserId: 1));

        key.IsDisabled.ShouldBe(expectedRevoked);

        if (expectedRevoked) outcome.ShouldBeNull();
        else outcome.Message.ShouldBe(missing.Message.Replace("6", "5"), "a key that is not the caller's must be indistinguishable from an id that does not exist");
    }

    [Fact]
    public async Task GetApiKeys_ReturnsMaskedKeys()
    {
        var keys = new List<UserAccountApiKey>
        {
            new() { Id = 1, UserAccountId = 1, ApiKey = "abcdefghijklmnop", Description = "Test key", IsDisabled = false, CreatedDate = DateTimeOffset.UtcNow },
        };
        _repository.Setup(r => r.Query<UserAccountApiKey>(It.IsAny<Expression<Func<UserAccountApiKey, bool>>>()))
            .Returns(keys.AsQueryable().BuildMock());

        var result = await _sut.GetApiKeysAsync(userId: 1);

        result.Count.ShouldBe(1);
        result[0].MaskedKey.ShouldBe("abcd****mnop");
        result[0].Description.ShouldBe("Test key");
    }

    [Fact]
    public async Task CreateApiKey_UserKey_StoresHashAndHint_NeverTheRawValue()
    {
        UserAccountApiKey inserted = null;
        _repository.Setup(r => r.InsertAsync(It.IsAny<UserAccountApiKey>(), It.IsAny<CancellationToken>())).Callback<UserAccountApiKey, CancellationToken>((k, _) => inserted = k);

        var result = await _sut.CreateApiKeyAsync(userId: 1, description: "CI pipeline");

        result.ApiKey.ShouldMatch("^API-[A-Z0-9]{32}$");
        inserted.Kind.ShouldBe(ApiKeyKind.User);
        inserted.KeyHash.ShouldBe(ApiKeyMaterial.Hash(result.ApiKey));
        inserted.KeyHint.ShouldBe(result.ApiKey.Substring(0, 8));
        inserted.ApiKey.ShouldNotContain(result.ApiKey);
        inserted.ExpiresAt.ShouldBeNull(customMessage: "a key created without an expiry must never expire, as before");
    }

    [Fact]
    public async Task CreateApiKey_BootstrapKey_KeepsTheRawValueReadable()
    {
        UserAccountApiKey inserted = null;
        _repository.Setup(r => r.InsertAsync(It.IsAny<UserAccountApiKey>(), It.IsAny<CancellationToken>())).Callback<UserAccountApiKey, CancellationToken>((k, _) => inserted = k);

        var result = await _sut.CreateApiKeyAsync(CurrentUsers.InternalUser.Id, MachineScriptService.TentacleBootstrapKeyDescription);

        inserted.Kind.ShouldBe(ApiKeyKind.Bootstrap);
        inserted.ApiKey.ShouldBe(result.ApiKey, customMessage: "install scripts embed the bootstrap key, and older replicas still look it up by plaintext");
        inserted.KeyHash.ShouldBe(ApiKeyMaterial.Hash(result.ApiKey));
    }

    [Fact]
    public async Task CreateApiKey_WithExpiresInDays_StoresTheExpiry()
    {
        UserAccountApiKey inserted = null;
        _repository.Setup(r => r.InsertAsync(It.IsAny<UserAccountApiKey>(), It.IsAny<CancellationToken>())).Callback<UserAccountApiKey, CancellationToken>((k, _) => inserted = k);

        var before = DateTimeOffset.UtcNow;
        await _sut.CreateApiKeyAsync(1, new CreateApiKeyCommand { Description = "short-lived", ExpiresInDays = 30 });

        inserted.ExpiresAt.ShouldNotBeNull();
        inserted.ExpiresAt.Value.ShouldBeInRange(before.AddDays(30), DateTimeOffset.UtcNow.AddDays(30));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(-60, true)]
    [InlineData(3600, false)]
    public async Task GetByApiKey_FindsByHash_AndHonoursExpiry(int? expiresInSeconds, bool expectNull)
    {
        var raw = SampleApiKeys.Current;
        var rows = new List<UserAccountApiKey> { new() { Id = 3, UserAccountId = 1, ApiKey = "placeholder", KeyHash = ApiKeyMaterial.Hash(raw), ExpiresAt = expiresInSeconds.HasValue ? DateTimeOffset.UtcNow.AddSeconds(expiresInSeconds.Value) : null } };
        _repository.Setup(r => r.FirstOrDefaultAsync(It.IsAny<Expression<Func<UserAccountApiKey, bool>>>(), It.IsAny<CancellationToken>())).ReturnsAsync((Expression<Func<UserAccountApiKey, bool>> p, CancellationToken _) => rows.AsQueryable().FirstOrDefault(p));
        SetupFindUser(new UserAccount { Id = 1, UserName = "alice" });

        var user = await _sut.GetByApiKeyAsync(raw);

        (user == null).ShouldBe(expectNull);
    }

    [Fact]
    public async Task DisableApiKeysByDescription_EvictsTheDisabledKeysFromTheCache()
    {
        var rotated = new UserAccountApiKey { Id = 9, UserAccountId = CurrentUsers.InternalUser.Id, ApiKey = "bootstrap-raw", KeyHash = ApiKeyMaterial.Hash("bootstrap-raw"), Description = MachineScriptService.TentacleBootstrapKeyDescription };
        _repository.Setup(r => r.ToListAsync(It.IsAny<Expression<Func<UserAccountApiKey, bool>>>(), It.IsAny<CancellationToken>())).ReturnsAsync(new List<UserAccountApiKey> { rotated });
        _repository.Setup(r => r.Query<UserAccountApiKey>(It.IsAny<Expression<Func<UserAccountApiKey, bool>>>())).Returns(new List<UserAccountApiKey>().AsQueryable().BuildMock());

        var count = await _sut.DisableApiKeysByDescriptionAsync(CurrentUsers.InternalUser.Id, MachineScriptService.TentacleBootstrapKeyDescription);

        count.ShouldBe(1);
        rotated.IsDisabled.ShouldBeTrue();
        _cacheManager.Verify(c => c.RemoveAsync(ApiKeyCacheKeys.ForRawKey("bootstrap-raw"), It.IsAny<ICachingSetting>(), It.IsAny<CancellationToken>()), Times.Once, failMessage: "a rotated key's cached identity must go, or it keeps authenticating until the cache entry ages out");
        _cacheManager.Verify(c => c.RemoveAsync("auth:apikey:user:bootstrap-raw", It.IsAny<ICachingSetting>(), It.IsAny<CancellationToken>()), Times.Once, failMessage: "a leaked bootstrap key must stop working on replicas still on the previous release as well");
    }

    [Fact]
    public async Task GetApiKeys_HashedKey_ShowsHintExpiryAndLastUse()
    {
        var expiresAt = DateTimeOffset.UtcNow.AddMinutes(-5);
        var lastUsedAt = DateTimeOffset.UtcNow.AddHours(-2);
        var keys = new List<UserAccountApiKey>
        {
            new() { Id = 2, UserAccountId = 1, ApiKey = ApiKeyMaterial.StoredValue(SampleApiKeys.Current, ApiKeyMaterial.Hash(SampleApiKeys.Current), ApiKeyKind.User), KeyHint = SampleApiKeys.CurrentHint, Description = "ci", ExpiresAt = expiresAt, LastUsedAt = lastUsedAt, CreatedDate = DateTimeOffset.UtcNow },
        };
        _repository.Setup(r => r.Query<UserAccountApiKey>(It.IsAny<Expression<Func<UserAccountApiKey, bool>>>())).Returns(keys.AsQueryable().BuildMock());

        var result = await _sut.GetApiKeysAsync(userId: 1);

        result[0].MaskedKey.ShouldBe($"{SampleApiKeys.CurrentHint}****");
        result[0].Hint.ShouldBe(SampleApiKeys.CurrentHint);
        result[0].ExpiresAt.ShouldBe(expiresAt);
        result[0].LastUsedAt.ShouldBe(lastUsedAt);
        result[0].IsExpired.ShouldBeTrue();
    }

    #endregion

    #region Login — MustChangePassword

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Login_ReturnsMustChangePasswordFlag(bool mustChange)
    {
        var user = CreateUserWithPassword("Test@123456");
        user.MustChangePassword = mustChange;

        _repository.Setup(r => r.FirstOrDefaultAsync<UserAccount>(It.IsAny<Expression<Func<UserAccount, bool>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(user);
        _tokenService.Setup(t => t.GenerateToken(It.IsAny<UserAccount>()))
            .Returns(("fake-token", DateTime.UtcNow.AddHours(1)));

        var result = await _sut.LoginAsync(new LoginRequest { UserName = user.UserName, Password = "Test@123456" });

        result.MustChangePassword.ShouldBe(mustChange);
    }

    #endregion

    #region Service accounts

    [Theory]
    [InlineData(false, "wrong-password")]   // a person with a wrong password: the reference failure
    [InlineData(true, "Test@123456")]       // a service account, even with the password its hash would accept
    [InlineData(true, "")]                  // a service account with the empty password its stored hash holds
    [InlineData(true, "anything")]
    public async Task Login_ServiceAccount_FailsExactlyLikeAWrongPassword(bool isService, string password)
    {
        var user = CreateUserWithPassword("Test@123456");
        user.IsService = isService;
        SetupFindUser(user);

        var ex = await Should.ThrowAsync<UnauthorizedAccessException>(() => _sut.LoginAsync(new LoginRequest { UserName = user.UserName, Password = password }));

        ex.Message.ShouldBe("Invalid username or password", "a service account must not be told apart from a wrong password");
        _tokenService.Verify(t => t.GenerateToken(It.IsAny<UserAccount>()), Times.Never);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Test@123456")]
    public async Task CreateUser_ServiceAccount_NeedsNoPassword_AndStoresNoUsableOne(string password)
    {
        UserAccount inserted = null;
        _repository.Setup(r => r.AnyAsync<UserAccount>(It.IsAny<Expression<Func<UserAccount, bool>>>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
        _repository.Setup(r => r.InsertAsync(It.IsAny<UserAccount>(), It.IsAny<CancellationToken>())).Callback<UserAccount, CancellationToken>((u, _) => inserted = u);
        _teamDataProvider.Setup(p => p.GetAllBySpaceAsync(0, It.IsAny<CancellationToken>())).ReturnsAsync(new List<Team>());

        var result = await _sut.CreateUserAsync(new CreateUserCommand { UserName = "publisher", Password = password, IsService = true });

        result.UserAccount.IsService.ShouldBeTrue();
        inserted.IsService.ShouldBeTrue();
        inserted.PasswordHash.ShouldBeEmpty("a service account has no usable password, whatever the request carried");
        _passwordHasher.VerifyHashedPassword(inserted, inserted.PasswordHash, password ?? string.Empty).ShouldBe(PasswordVerificationResult.Failed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12345")]
    public async Task CreateUser_Person_StillNeedsAnAcceptablePassword(string password)
    {
        _repository.Setup(r => r.AnyAsync<UserAccount>(It.IsAny<Expression<Func<UserAccount, bool>>>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

        await Should.ThrowAsync<ArgumentException>(() => _sut.CreateUserAsync(new CreateUserCommand { UserName = "alice", Password = password }));
    }

    #endregion

    #region User Queries — TwoFactorEnabled

    [Fact]
    public async Task GetAllAndList_PopulateTwoFactorEnabledOnlyForActiveEnrollments()
    {
        var users = new List<UserAccount>
        {
            new() { Id = 1, UserName = "alice", DisplayName = "Alice", IsSystem = false },
            new() { Id = 2, UserName = "bob", DisplayName = "Bob", IsSystem = false },
            new() { Id = 3, UserName = "carol", DisplayName = "Carol", IsSystem = false }
        };
        var mfaRows = new List<UserAccountMfa>
        {
            new() { UserAccountId = 1, EnabledAt = DateTimeOffset.UtcNow },
            new() { UserAccountId = 2, EnabledAt = null, PendingSecretCiphertext = "pending-only" }
        };

        _repository.Setup(r => r.Query(It.IsAny<Expression<Func<UserAccount, bool>>>()))
            .Returns((Expression<Func<UserAccount, bool>> predicate) => users.AsQueryable().Where(predicate).BuildMock());
        _repository.Setup(r => r.QueryNoTracking(It.IsAny<Expression<Func<UserAccountMfa, bool>>>()))
            .Returns((Expression<Func<UserAccountMfa, bool>> predicate) => mfaRows.AsQueryable().Where(predicate).BuildMock());

        var all = await _sut.GetAllAsync();
        var paged = await _sut.ListAsync(new ListUsersRequest { Skip = 0, Take = 10 });

        all.Single(u => u.Id == 1).TwoFactorEnabled.ShouldBeTrue();
        all.Single(u => u.Id == 2).TwoFactorEnabled.ShouldBeFalse();
        all.Single(u => u.Id == 3).TwoFactorEnabled.ShouldBeFalse();

        paged.TotalCount.ShouldBe(3);
        paged.Items.Single(u => u.Id == 1).TwoFactorEnabled.ShouldBeTrue();
        paged.Items.Single(u => u.Id == 2).TwoFactorEnabled.ShouldBeFalse();
        paged.Items.Single(u => u.Id == 3).TwoFactorEnabled.ShouldBeFalse();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task GetById_PopulatesTwoFactorEnabled(bool hasActiveMfa)
    {
        SetupFindUser(new UserAccount { Id = 7, UserName = "alice", DisplayName = "Alice" });
        _repository.Setup(r => r.AnyAsync(It.IsAny<Expression<Func<UserAccountMfa, bool>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(hasActiveMfa);

        var dto = await _sut.GetByIdAsync(7);

        dto.ShouldNotBeNull();
        dto.TwoFactorEnabled.ShouldBe(hasActiveMfa);
    }

    #endregion

    #region Helpers

    private UserAccount CreateUserWithPassword(string password)
    {
        var user = new UserAccount
        {
            Id = 1,
            UserName = "testuser",
            NormalizedUserName = "TESTUSER",
            DisplayName = "Test User",
            IsDisabled = false,
            IsSystem = false,
        };

        user.PasswordHash = _passwordHasher.HashPassword(user, password);

        return user;
    }

    /// <summary>A hash made with fewer rounds than today's: the next sign-in stores the password again.</summary>
    private static string AsAnOlderVersionStoredIt(UserAccount user, string password) => new PasswordHasher<UserAccount>(Options.Create(new PasswordHasherOptions { IterationCount = 1000 })).HashPassword(user, password);

    private Task SaveAsync(Saving saving, UserAccount user) => saving switch
    {
        Saving.ANewPassword => _sut.ChangePasswordAsync(user.Id, "OldPass123", "NewPass123", isSelf: true),
        Saving.ANewStatus => _sut.UpdateUserStatusAsync(user.Id, isDisabled: true, currentUserId: 999),
        _ => _sut.LoginAsync(new LoginRequest { UserName = user.UserName, Password = "OldPass123" })
    };

    private void SetupFindUser(UserAccount user)
    {
        _repository.Setup(r => r.FirstOrDefaultAsync<UserAccount>(It.IsAny<Expression<Func<UserAccount, bool>>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(user);
    }

    #endregion
}
