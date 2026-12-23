using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Squid.Core.Jobs.RecurringJobs;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.Authentication.TwoFactor;
using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Core.Services.Security;
using Squid.Core.Services.Security.Rewrap;
using Squid.Core.Settings.Authentication;
using Squid.Core.Settings.Security;
using Squid.Message.Constants;

namespace Squid.IntegrationTests.Services.Authentication.TwoFactor;

/// <summary>
/// Real PostgreSQL integration coverage for MFA infrastructure components:
/// <see cref="UserAccountMfaRewrapTarget"/>, <see cref="MfaRateLimiter"/>,
/// <see cref="MfaCleanupRecurringJob"/>, and single-query <see cref="JwtSessionValidator"/>.
/// </summary>
public sealed class MfaInfrastructureIntegrationTests : IntegrationTestBase<MfaInfrastructureIntegrationTests>
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 23, 14, 0, 0, TimeSpan.Zero);
    private static readonly TestClock Clock = new(BaseUtc);

    public MfaInfrastructureIntegrationTests()
        : base("MfaInfrastructure", "squid_it_mfa_infrastructure", RegisterFakes)
    {
    }

    private static void RegisterFakes(ContainerBuilder builder)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Authentication:Jwt:SymmetricKey"] = "squid-integration-mfa-infrastructure-key"
            })
            .Build();

        builder.RegisterInstance(new UserTokenService(configuration)).As<IUserTokenService>();
        builder.RegisterInstance<TimeProvider>(Clock).SingleInstance();
    }

    [Fact]
    public async Task UserAccountMfaRewrapTarget_RewrapsDualColumnsWithCas_RefusesMalformed_AndPagesWithBudget()
    {
        var key0 = GenerateStrongKey(1);
        var key1 = GenerateStrongKey(2);

        var v2Service = BuildEncryptionService(writeFormat: "V2", activeKeyId: 0, new Dictionary<string, string> { ["0"] = key0 });
        var v3Service = BuildEncryptionService(writeFormat: "V3", activeKeyId: 1, new Dictionary<string, string> { ["0"] = key0, ["1"] = key1 });

        var user1 = await AddUserAsync("rewrap-dual");
        var user2 = await AddUserAsync("rewrap-pending");
        var user3 = await AddUserAsync("rewrap-malformed");
        var user4 = await AddUserAsync("rewrap-already-v3");

        var secret1 = "SECRET_ACTIVE_USER_1";
        var pending1 = "SECRET_PENDING_USER_1";
        var pending2 = "SECRET_PENDING_USER_2";
        var secret4 = "SECRET_CURRENT_USER_4";

        await Run<IRepository, IUnitOfWork>(async (repo, uow) =>
        {
            await repo.InsertAsync(new UserAccountMfa
            {
                UserAccountId = user1,
                FactorType = MfaFactorTypes.Totp,
                SecretCiphertext = v2Service.Encrypt(secret1, new EncryptionContext(EncryptionPurposes.TwoFactorSecret, user1)),
                PendingSecretCiphertext = v2Service.Encrypt(pending1, new EncryptionContext(EncryptionPurposes.TwoFactorSecret, user1)),
                EnabledAt = Clock.GetUtcNow(),
                UpdatedAt = Clock.GetUtcNow()
            });
            await repo.InsertAsync(new UserAccountMfa
            {
                UserAccountId = user2,
                FactorType = MfaFactorTypes.Totp,
                PendingSecretCiphertext = v2Service.Encrypt(pending2, new EncryptionContext(EncryptionPurposes.TwoFactorSecret, user2)),
                UpdatedAt = Clock.GetUtcNow()
            });
            await repo.InsertAsync(new UserAccountMfa
            {
                UserAccountId = user3,
                FactorType = MfaFactorTypes.Totp,
                SecretCiphertext = "plaintext-must-be-refused",
                EnabledAt = Clock.GetUtcNow(),
                UpdatedAt = Clock.GetUtcNow()
            });
            await repo.InsertAsync(new UserAccountMfa
            {
                UserAccountId = user4,
                FactorType = MfaFactorTypes.Totp,
                SecretCiphertext = v3Service.Encrypt(secret4, new EncryptionContext(EncryptionPurposes.TwoFactorSecret, user4)),
                EnabledAt = Clock.GetUtcNow(),
                UpdatedAt = Clock.GetUtcNow()
            });
            await uow.SaveChangesAsync();
        });

        // First run with maxBatches = 2: rewraps user1's SecretCiphertext + PendingSecretCiphertext (2 columns), leaves user2 & user3 stale.
        var firstRun = await Run<IRepository, AtRestRewrapTargetResult>(repo =>
            new UserAccountMfaRewrapTarget(repo, v3Service).RewrapAsync(maxBatches: 2, batchDelay: TimeSpan.Zero));

        firstRun.TargetName.ShouldBe("user_account_mfa");
        firstRun.RewrappedCount.ShouldBe(2);
        firstRun.FailedCount.ShouldBe(0);
        firstRun.RemainingCount.ShouldBe(2); // user2 (stale) + user3 (malformed)

        // Second run: rewraps user2's PendingSecretCiphertext, refuses user3's plaintext without mutating it.
        var secondRun = await Run<IRepository, AtRestRewrapTargetResult>(repo =>
            new UserAccountMfaRewrapTarget(repo, v3Service).RewrapAsync(maxBatches: 10, batchDelay: TimeSpan.Zero));

        secondRun.RewrappedCount.ShouldBe(1);
        secondRun.FailedCount.ShouldBe(1);
        secondRun.RemainingCount.ShouldBe(1); // user3 remains malformed

        // Verify persisted rows decrypt cleanly to original plaintexts and malformed row was untouched.
        var rows = await Run<IRepository, Dictionary<int, UserAccountMfa>>(repo => repo
            .QueryNoTracking<UserAccountMfa>()
            .ToDictionaryAsync(m => m.UserAccountId));

        v3Service.IsCurrentFormatAndKey(rows[user1].SecretCiphertext).ShouldBeTrue();
        v3Service.IsCurrentFormatAndKey(rows[user1].PendingSecretCiphertext).ShouldBeTrue();
        v3Service.Decrypt(rows[user1].SecretCiphertext, new EncryptionContext(EncryptionPurposes.TwoFactorSecret, user1)).ShouldBe(secret1);
        v3Service.Decrypt(rows[user1].PendingSecretCiphertext, new EncryptionContext(EncryptionPurposes.TwoFactorSecret, user1)).ShouldBe(pending1);

        v3Service.IsCurrentFormatAndKey(rows[user2].PendingSecretCiphertext).ShouldBeTrue();
        v3Service.Decrypt(rows[user2].PendingSecretCiphertext, new EncryptionContext(EncryptionPurposes.TwoFactorSecret, user2)).ShouldBe(pending2);

        rows[user3].SecretCiphertext.ShouldBe("plaintext-must-be-refused");
        v3Service.Decrypt(rows[user4].SecretCiphertext, new EncryptionContext(EncryptionPurposes.TwoFactorSecret, user4)).ShouldBe(secret4);
    }

    [Fact]
    public async Task MfaRateLimiter_EnforcesAccountAndIpBuckets_ResetsAccount_AndPurgesExpiredOnly()
    {
        var setting = new TwoFactorAuthenticationSetting
        {
            RateLimitWindowSeconds = 120,
            RateLimitBlockSeconds = 60,
            RateLimitMaxAccountAttempts = 3,
            RateLimitMaxIpAttempts = 5
        };
        var account = $"user:rl-{Guid.NewGuid():N}";
        var ip = $"198.51.100.{Random.Shared.Next(1, 250)}";

        await Run<IMfaRateLimiter>(async limiter =>
        {
            // Account reaches maxAttempts (3) while IP (max 5) is still unblocked.
            for (var i = 0; i < 3; i++)
                await limiter.RecordFailureAsync(account, ip);

            var blocked = await Should.ThrowAsync<MfaRateLimitedException>(() => limiter.EnsureAllowedAsync(account, null));
            blocked.RetryAfterSeconds.ShouldBeInRange(1, 60);
            await limiter.EnsureAllowedAsync(null, ip);

            // Resetting account clears account bucket while IP bucket retains its 3 prior failures.
            await limiter.ResetAccountAsync(account);
            await limiter.EnsureAllowedAsync(account, ip);

            // 2 more IP failures push IP to 5 -> IP blocked!
            await limiter.RecordFailureAsync(null, ip);
            await limiter.RecordFailureAsync(null, ip);
            await Should.ThrowAsync<MfaRateLimitedException>(() => limiter.EnsureAllowedAsync(account, ip));
        }, b => b.RegisterInstance(setting));

        // Create an expired non-blocked row and an active blocked row, then verify PurgeExpiredAsync only deletes expired rows.
        var staleAccount = $"user:stale-{Guid.NewGuid():N}";
        await Run<IMfaRateLimiter>(limiter => limiter.RecordFailureAsync(staleAccount, null), b => b.RegisterInstance(setting));

        Clock.Advance(TimeSpan.FromSeconds(130)); // Past 120s window and 60s block.

        // Record a fresh active block on a third account so we verify active blocks survive purge.
        var activeBlockedAccount = $"user:active-block-{Guid.NewGuid():N}";
        await Run<IMfaRateLimiter>(async limiter =>
        {
            for (var i = 0; i < 3; i++)
                await limiter.RecordFailureAsync(activeBlockedAccount, null);

            var purged = await limiter.PurgeExpiredAsync();
            purged.ShouldBeGreaterThanOrEqualTo(2); // staleAccount + expired ip bucket

            await Should.ThrowAsync<MfaRateLimitedException>(() => limiter.EnsureAllowedAsync(activeBlockedAccount, null));
        }, b => b.RegisterInstance(setting));
    }

    [Fact]
    public async Task MfaCleanupRecurringJob_PurgesExpiredChallengesRateLimitsAndStalePending_PreservingActiveRecords()
    {
        var activeUser = await AddUserAsync("cleanup-active");
        var stalePendingUser = await AddUserAsync("cleanup-stale-pending");
        var now = Clock.GetUtcNow();

        Guid expiredChallengeId = Guid.Empty;
        Guid consumedChallengeId = Guid.Empty;
        Guid activeChallengeId = Guid.Empty;

        await Run<IRepository, IUnitOfWork>(async (repo, uow) =>
        {
            var expiredChallenge = new MfaAuthChallenge
            {
                Id = Guid.NewGuid(),
                UserAccountId = activeUser,
                TokenHash = MfaChallengeStore.HashToken($"exp-{Guid.NewGuid():N}"),
                Purpose = MfaChallengePurposes.LoginVerify,
                ExpiresAt = now.AddMinutes(-1),
                CreatedAt = now.AddMinutes(-6)
            };
            var consumedChallenge = new MfaAuthChallenge
            {
                Id = Guid.NewGuid(),
                UserAccountId = activeUser,
                TokenHash = MfaChallengeStore.HashToken($"con-{Guid.NewGuid():N}"),
                Purpose = MfaChallengePurposes.LoginVerify,
                ExpiresAt = now.AddMinutes(5),
                ConsumedAt = now.AddSeconds(-10),
                CreatedAt = now.AddMinutes(-1)
            };
            var activeChallenge = new MfaAuthChallenge
            {
                Id = Guid.NewGuid(),
                UserAccountId = activeUser,
                TokenHash = MfaChallengeStore.HashToken($"act-{Guid.NewGuid():N}"),
                Purpose = MfaChallengePurposes.LoginVerify,
                ExpiresAt = now.AddMinutes(5),
                CreatedAt = now
            };

            expiredChallengeId = expiredChallenge.Id;
            consumedChallengeId = consumedChallenge.Id;
            activeChallengeId = activeChallenge.Id;

            await repo.InsertAsync(expiredChallenge);
            await repo.InsertAsync(consumedChallenge);
            await repo.InsertAsync(activeChallenge);

            await repo.InsertAsync(new UserAccountMfa
            {
                UserAccountId = activeUser,
                FactorType = MfaFactorTypes.Totp,
                SecretCiphertext = "SQUID_ENCRYPTED_V3:active",
                EnabledAt = now.AddDays(-10),
                UpdatedAt = now.AddDays(-10)
            });
            await repo.InsertAsync(new UserAccountMfa
            {
                UserAccountId = stalePendingUser,
                FactorType = MfaFactorTypes.Totp,
                PendingSecretCiphertext = "SQUID_ENCRYPTED_V3:stale-pending",
                EnabledAt = null,
                UpdatedAt = now.AddSeconds(-(TwoFactorAuthenticationSetting.DefaultChallengeLifetimeSeconds + 30))
            });

            await uow.SaveChangesAsync();
        });

        await Run<MfaCleanupRecurringJob>(job => job.Execute());

        await Run<IRepository>(async repo =>
        {
            (await repo.AnyAsync<MfaAuthChallenge>(c => c.Id == expiredChallengeId)).ShouldBeFalse();
            (await repo.AnyAsync<MfaAuthChallenge>(c => c.Id == consumedChallengeId)).ShouldBeFalse();
            (await repo.AnyAsync<MfaAuthChallenge>(c => c.Id == activeChallengeId)).ShouldBeTrue();

            (await repo.AnyAsync<UserAccountMfa>(m => m.UserAccountId == activeUser)).ShouldBeTrue();
            (await repo.AnyAsync<UserAccountMfa>(m => m.UserAccountId == stalePendingUser)).ShouldBeFalse();
        });
    }

    [Fact]
    public async Task JwtSessionValidator_SingleQuery_EnforcesPolicySignInVersionAndEnrollmentOnPostgres()
    {
        var userId = await AddUserAsync("jwt-single-query");
        await Run<IRepository>(r => r.ExecuteDeleteAsync<AuthenticationSettings>(_ => true));

        var pwdPrincipal = BuildPrincipal(userId, signInVersion: 0, AuthMethodValues.Password);
        var mfaPrincipal = BuildPrincipal(userId, signInVersion: 0, AuthMethodValues.Password, AuthMethodValues.Mfa, MfaFactorTypes.Totp);

        // Policy OFF (no settings row): password-only JWT is valid.
        (await Run<IJwtSessionValidator, JwtSessionValidationResult>(v => v.ValidateAsync(pwdPrincipal))).IsValid.ShouldBeTrue();

        // Turn policy ON: password-only JWT rejected (TwoFactorRequired); MFA JWT without enrollment also rejected (TwoFactorRequired).
        await Run<IRepository, IUnitOfWork>(async (repo, uow) =>
        {
            await repo.InsertAsync(new AuthenticationSettings { Id = AuthenticationSettings.SingletonId, RequireTwoFactor = true, TwoFactorPolicyVersion = 1 });
            await uow.SaveChangesAsync();
        });

        var pwdBlocked = await Run<IJwtSessionValidator, JwtSessionValidationResult>(v => v.ValidateAsync(pwdPrincipal));
        pwdBlocked.IsValid.ShouldBeFalse();
        pwdBlocked.ErrorKind.ShouldBe(TwoFactorErrorKinds.TwoFactorRequired);

        var unenrolledMfa = await Run<IJwtSessionValidator, JwtSessionValidationResult>(v => v.ValidateAsync(mfaPrincipal));
        unenrolledMfa.IsValid.ShouldBeFalse();
        unenrolledMfa.ErrorKind.ShouldBe(TwoFactorErrorKinds.TwoFactorRequired);

        // Enroll user -> MFA JWT becomes valid, stale SignInVersion still fails with SessionRevoked.
        await Run<IRepository, IUnitOfWork>(async (repo, uow) =>
        {
            await repo.InsertAsync(new UserAccountMfa
            {
                UserAccountId = userId,
                FactorType = MfaFactorTypes.Totp,
                SecretCiphertext = "SQUID_ENCRYPTED_V3:enrolled",
                EnabledAt = Clock.GetUtcNow(),
                UpdatedAt = Clock.GetUtcNow()
            });
            await uow.SaveChangesAsync();
        });

        (await Run<IJwtSessionValidator, JwtSessionValidationResult>(v => v.ValidateAsync(mfaPrincipal))).IsValid.ShouldBeTrue();

        var staleVersionPrincipal = BuildPrincipal(userId, signInVersion: 99, AuthMethodValues.Password, AuthMethodValues.Mfa);
        var revoked = await Run<IJwtSessionValidator, JwtSessionValidationResult>(v => v.ValidateAsync(staleVersionPrincipal));
        revoked.IsValid.ShouldBeFalse();
        revoked.ErrorKind.ShouldBe(TwoFactorErrorKinds.SessionRevoked);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private async Task<int> AddUserAsync(string prefix)
    {
        var user = new UserAccount
        {
            UserName = $"{prefix}-{Guid.NewGuid():N}",
            NormalizedUserName = string.Empty,
            DisplayName = prefix,
            PasswordHash = "integration-test-password",
            CreatedDate = Clock.GetUtcNow(),
            LastModifiedDate = Clock.GetUtcNow()
        };
        user.NormalizedUserName = user.UserName.ToUpperInvariant();

        await Run<IRepository, IUnitOfWork>(async (repo, uow) =>
        {
            await repo.InsertAsync(user);
            await uow.SaveChangesAsync();
        });

        return user.Id;
    }

    private static string GenerateStrongKey(byte seed)
    {
        var bytes = new byte[32];
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] = (byte)(seed * 31 + i + 1);
        return Convert.ToBase64String(bytes);
    }

    private static VariableEncryptionService BuildEncryptionService(string writeFormat, int activeKeyId, Dictionary<string, string> keys)
    {
        var values = new Dictionary<string, string>
        {
            ["Security:VariableEncryption:WriteFormat"] = writeFormat,
            ["Security:VariableEncryption:ActiveKeyId"] = activeKeyId.ToString()
        };
        foreach (var (id, value) in keys)
            values[$"Security:VariableEncryption:Keys:{id}"] = value;

        var config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var setting = new SecuritySetting(config);
        return new VariableEncryptionService(setting);
    }

    private static ClaimsPrincipal BuildPrincipal(int userId, int signInVersion, params string[] authMethods)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, userId.ToString()),
            new(SquidClaimTypes.SignInVersion, signInVersion.ToString())
        };
        foreach (var method in authMethods)
            claims.Add(new Claim(SquidClaimTypes.AuthMethod, method));

        return new ClaimsPrincipal(new ClaimsIdentity(claims, AuthenticationSchemeConstants.JwtSessionAuthenticationType));
    }

    private sealed class TestClock(DateTimeOffset startUtc) : TimeProvider
    {
        private long _utcTicks = startUtc.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

        public void Advance(TimeSpan delta) => Interlocked.Add(ref _utcTicks, delta.Ticks);
    }
}
