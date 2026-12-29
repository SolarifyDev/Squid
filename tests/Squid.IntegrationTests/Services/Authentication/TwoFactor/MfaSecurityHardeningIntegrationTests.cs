using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Account;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.Authentication.Settings;
using Squid.Core.Services.Authentication.TwoFactor;
using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Caching;
using Squid.Core.Services.Events;
using Squid.Core.Services.Teams;
using Squid.Core.Settings.Authentication;
using Squid.IntegrationTests.Services.Account;
using Squid.Message.Commands.Account;
using Squid.Message.Commands.Authentication;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Account;
using Squid.Message.Models.Events;
using Squid.Message.Requests.Account;
using Squid.Message.Requests.Events;

namespace Squid.IntegrationTests.Services.Authentication.TwoFactor;

/// <summary>
/// Real PostgreSQL verification of MFA security, concurrency, rate-limiting, pending-secret TTL,
/// permission boundaries, transactional timestep rollback, and audit attribution.
/// </summary>
public sealed class MfaSecurityHardeningIntegrationTests : IntegrationTestBase<MfaSecurityHardeningIntegrationTests>
{
    private static readonly DateTimeOffset BaseUtc = new(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
    private static readonly TestClock Clock = new(BaseUtc);

    public MfaSecurityHardeningIntegrationTests()
        : base("MfaSecurityHardening", "squid_it_mfa_security_hardening", RegisterFakes)
    {
    }

    private static void RegisterFakes(ContainerBuilder builder)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Authentication:Jwt:SymmetricKey"] = "squid-integration-mfa-security-hardening-key"
            })
            .Build();

        builder.RegisterInstance(new UserTokenService(configuration)).As<IUserTokenService>();
        builder.RegisterInstance(new MfaRateLimitKeyProvider(configuration)).As<IMfaRateLimitKeyProvider>().SingleInstance();
        builder.RegisterInstance<TimeProvider>(Clock).SingleInstance();
    }

    [Fact]
    public async Task RateLimiter_ExpiredBlock_ResetsWindowInsteadOfReblockingOnSingleTypo()
    {
        var setting = new TwoFactorAuthenticationSetting
        {
            RateLimitWindowSeconds = 300,
            RateLimitBlockSeconds = 60,
            RateLimitMaxAccountAttempts = 3,
            RateLimitMaxIpAttempts = 30
        };
        var subject = $"user:block-reset-{Guid.NewGuid():N}";

        await Run<IMfaRateLimiter>(async limiter =>
        {
            for (var i = 0; i < 3; i++)
                await limiter.RecordFailureAsync(subject, null);

            await Should.ThrowAsync<MfaRateLimitedException>(() => limiter.EnsureAllowedAsync(subject, null));
        }, b => b.RegisterInstance(setting));

        // Block expires at +60s while the 300s window is still open.
        Clock.Advance(TimeSpan.FromSeconds(65));

        await Run<IMfaRateLimiter>(async limiter =>
        {
            await limiter.EnsureAllowedAsync(subject, null);

            // A single typo after block expiry must start a fresh window (attempts = 1), NOT immediately re-block.
            await limiter.RecordFailureAsync(subject, null);
            await limiter.EnsureAllowedAsync(subject, null);

            // Reaching maxAttempts (3) in the new window blocks again.
            await limiter.RecordFailureAsync(subject, null);
            await limiter.RecordFailureAsync(subject, null);
            await Should.ThrowAsync<MfaRateLimitedException>(() => limiter.EnsureAllowedAsync(subject, null));
        }, b => b.RegisterInstance(setting));
    }

    [Fact]
    public async Task AnonymousChallenge_InvalidTokens_RecordIpFailuresAndEnforceRateLimit()
    {
        var setting = new TwoFactorAuthenticationSetting
        {
            RateLimitWindowSeconds = 300,
            RateLimitBlockSeconds = 120,
            RateLimitMaxAccountAttempts = 10,
            RateLimitMaxIpAttempts = 5
        };
        var ipResolver = new FixedIpResolver($"203.0.113.{Random.Shared.Next(10, 240)}");

        void Register(ContainerBuilder b)
        {
            b.RegisterInstance(setting);
            b.RegisterInstance(ipResolver).As<IMfaClientIpResolver>();
            b.RegisterInstance(new RecordingCacheManager()).As<ICacheManager>();
        }

        await Run<IMfaEnrollmentService, IMfaLoginChallengeService>(async (enrollment, loginChallenge) =>
        {
            await Should.ThrowAsync<MfaChallengeInvalidException>(() =>
                enrollment.StartEnrollmentAsync(new StartMfaEnrollmentCommand { ChallengeToken = "bad-1" }));
            await Should.ThrowAsync<MfaChallengeInvalidException>(() =>
                enrollment.ConfirmEnrollmentAsync(new ConfirmMfaEnrollmentCommand { ChallengeToken = "bad-2", Code = "123456" }));
            await Should.ThrowAsync<MfaChallengeInvalidException>(() =>
                loginChallenge.VerifyLoginChallengeAsync(new VerifyMfaChallengeCommand { ChallengeToken = "bad-3", Code = "123456" }));
            await Should.ThrowAsync<MfaChallengeInvalidException>(() =>
                loginChallenge.CompletePasswordChangeChallengeAsync(new CompletePasswordChangeChallengeCommand { ChallengeToken = "bad-4", NewPassword = "ValidPassword123!" }));
            await Should.ThrowAsync<MfaChallengeInvalidException>(() =>
                loginChallenge.VerifyLoginChallengeAsync(new VerifyMfaChallengeCommand { ChallengeToken = "bad-5", Code = "123456" }));

            // 6th call from the same IP is rate-limited before touching challenge lookup.
            await Should.ThrowAsync<MfaRateLimitedException>(() =>
                enrollment.StartEnrollmentAsync(new StartMfaEnrollmentCommand { ChallengeToken = "bad-6" }));
        }, Register);
    }

    [Fact]
    public async Task PendingSecret_ExpiredOrUnreadable_IsRegeneratedAndPurged()
    {
        var userId = await AddUserAsync("pending-ttl");

        var firstSetup = await Run<IMfaEnrollmentService, MfaEnrollmentSetupDto>(service =>
            service.StartSelfEnrollmentAsync(userId, new StartSelfMfaEnrollmentCommand
            {
                CurrentPassword = DefaultTestPassword,
                FactorType = MfaFactorTypes.Totp
            }));

        // Advance past pending enrollment lifetime (ChallengeLifetimeSeconds = 300s).
        Clock.Advance(TimeSpan.FromSeconds(TwoFactorAuthenticationSetting.DefaultChallengeLifetimeSeconds + 10));

        await Should.ThrowAsync<MfaChallengeExpiredException>(() =>
            Run<IMfaEnrollmentService, MfaEnrollmentConfirmData>(service =>
                service.ConfirmSelfEnrollmentAsync(userId, new ConfirmSelfMfaEnrollmentCommand
                {
                    Code = ComputeTotp(firstSetup.ManualEntryKey)
                })));

        // Starting again after expiry must regenerate a fresh secret instead of reusing the stale one.
        var secondSetup = await Run<IMfaEnrollmentService, MfaEnrollmentSetupDto>(service =>
            service.StartSelfEnrollmentAsync(userId, new StartSelfMfaEnrollmentCommand
            {
                CurrentPassword = DefaultTestPassword,
                FactorType = MfaFactorTypes.Totp
            }));
        secondSetup.ManualEntryKey.ShouldNotBe(firstSetup.ManualEntryKey);

        // Simulate a real V3 ciphertext encrypted under a retired/unavailable key -> exercises Decrypt failure recovery.
        var retiredKeyConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Security:VariableEncryption:WriteFormat"] = "V3",
                ["Security:VariableEncryption:ActiveKeyId"] = "99",
                ["Security:VariableEncryption:Keys:99"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            })
            .Build();
        var retiredV3Ciphertext = new Squid.Core.Services.Security.VariableEncryptionService(
                new Squid.Core.Settings.Security.SecuritySetting(retiredKeyConfig))
            .EncryptV3("GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ", new Squid.Core.Services.Security.EncryptionContext(
                Squid.Core.Services.Security.EncryptionPurposes.TwoFactorSecret, userId));
        retiredV3Ciphertext.ShouldStartWith(Squid.Core.Services.Security.VariableEncryptionService.EncryptionPrefixV3);

        await Run<IRepository>(repo => repo.ExecuteUpdateAsync<UserAccountMfa>(
            m => m.UserAccountId == userId,
            s => s.SetProperty(m => m.PendingSecretCiphertext, retiredV3Ciphertext)));

        var recoveredSetup = await Run<IMfaEnrollmentService, MfaEnrollmentSetupDto>(service =>
            service.StartSelfEnrollmentAsync(userId, new StartSelfMfaEnrollmentCommand
            {
                CurrentPassword = DefaultTestPassword,
                FactorType = MfaFactorTypes.Totp
            }));
        recoveredSetup.ManualEntryKey.ShouldNotBe(secondSetup.ManualEntryKey);

        // Advance past TTL again and verify PurgeExpiredRecordsAsync cleans up stale un-enabled pending row.
        Clock.Advance(TimeSpan.FromSeconds(TwoFactorAuthenticationSetting.DefaultChallengeLifetimeSeconds + 10));

        var purged = await Run<IMfaAccountManagementService, int>(service => service.PurgeExpiredRecordsAsync());
        purged.ShouldBeGreaterThanOrEqualTo(1);

        var rowExists = await Run<IRepository, bool>(repo => repo.AnyAsync<UserAccountMfa>(m => m.UserAccountId == userId));
        rowExists.ShouldBeFalse();
    }

    [Fact]
    public async Task SensitiveAction_DownstreamFailure_RollsBackTimestepAndStillPersistsInvalidCodeRateLimit()
    {
        await ResetGlobalSettingsAsync();
        var adminId = await AddUserAsync("tx-admin");
        var adminSecret = await EnrollSelfAsync(adminId);

        Clock.Advance(TimeSpan.FromSeconds(35));
        await Run<IAuthenticationSettingsService, AuthenticationSettingsDto>(s => s.UpdateAsync(adminId, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = true,
            OperatorVerificationCode = ComputeTotp(adminSecret)
        }));

        // 1. Invalid code must persist rate-limit failure even though UpdateAsync runs inside a transaction.
        await Run<IRepository>(r => r.ExecuteDeleteAsync<MfaRateLimit>(_ => true));
        await Should.ThrowAsync<MfaVerificationFailedException>(() =>
            Run<IAuthenticationSettingsService, AuthenticationSettingsDto>(s => s.UpdateAsync(adminId, new UpdateAuthenticationSettingsCommand
            {
                RequireTwoFactor = false,
                OperatorVerificationCode = ComputeWrongTotp(adminSecret)
            })));

        var failedBucketCount = await Run<IRepository, int>(r => r.CountAsync<MfaRateLimit>(_ => true));
        failedBucketCount.ShouldBeGreaterThanOrEqualTo(1);

        // 2. Valid code + downstream audit failure -> rolls back LastAcceptedTimestep so the SAME code succeeds on retry.
        Clock.Advance(TimeSpan.FromSeconds(35));
        var retryableCode = ComputeTotp(adminSecret);

        var failingEvents = new FailingEventService(new IOException("Simulated audit failure"));

        await Should.ThrowAsync<IOException>(() =>
            Run<IAuthenticationSettingsService, AuthenticationSettingsDto>(
                s => s.UpdateAsync(adminId, new UpdateAuthenticationSettingsCommand
                {
                    RequireTwoFactor = false,
                    OperatorVerificationCode = retryableCode
                }),
                b => b.RegisterInstance(failingEvents).As<IEventService>()));

        // Same timestep, same code, NO clock advance -> must succeed now that audit works!
        var disabled = await Run<IAuthenticationSettingsService, AuthenticationSettingsDto>(s => s.UpdateAsync(adminId, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = false,
            OperatorVerificationCode = retryableCode
        }));

        disabled.RequireTwoFactor.ShouldBeFalse();
        disabled.TwoFactorEnforcedAt.ShouldBeNull();
    }

    [Fact]
    public async Task ReplayTimestepAdvance_RejectsFactorChangedAfterVerificationSnapshot()
    {
        var userId = await AddUserAsync("factor-replaced-after-read");
        await EnrollSelfAsync(userId);

        var verifiedSnapshot = await Run<IRepository, UserAccountMfa>(r => r
            .QueryNoTracking<UserAccountMfa>(m => m.UserAccountId == userId)
            .SingleAsync());
        var nextTimestep = verifiedSnapshot.LastAcceptedTimestep!.Value + 1;

        // Model a reset/re-enrollment completing after the caller read and verified its old factor,
        // but before it acquires the user lock and advances the replay timestep.
        await Run<IRepository>(r => r.ExecuteUpdateAsync<UserAccountMfa>(
            m => m.UserAccountId == userId,
            s => s.SetProperty(m => m.FactorType, "replacement_factor")
                .SetProperty(m => m.SecretCiphertext, "replacement-ciphertext")
                .SetProperty(m => m.LastAcceptedTimestep, (long?)null)));

        var advanced = await Run<IRepository, bool>(r => MfaServiceSupport.TryAdvanceReplayTimestepAsync(
            r,
            userId,
            verifiedSnapshot.FactorType,
            verifiedSnapshot.SecretCiphertext,
            nextTimestep,
            Clock.GetUtcNow(),
            CancellationToken.None));

        advanced.ShouldBeFalse();
        var current = await Run<IRepository, UserAccountMfa>(r => r
            .QueryNoTracking<UserAccountMfa>(m => m.UserAccountId == userId)
            .SingleAsync());
        current.FactorType.ShouldBe("replacement_factor");
        current.SecretCiphertext.ShouldBe("replacement-ciphertext");
        current.LastAcceptedTimestep.ShouldBeNull();
    }

    [Fact]
    public async Task PolicyUpdate_NoOpDoesNotEmitFakeAudit_AndDisableClearsEnforcedAt()
    {
        await ResetGlobalSettingsAsync();
        await Run<IRepository>(r => r.ExecuteDeleteAsync<Event>(e => e.Category == EventCategory.TwoFactorPolicyChanged));

        var adminId = await AddUserAsync("policy-admin");
        var adminSecret = await EnrollSelfAsync(adminId);

        Clock.Advance(TimeSpan.FromSeconds(35));
        var enabled = await Run<IAuthenticationSettingsService, AuthenticationSettingsDto>(s => s.UpdateAsync(adminId, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = true,
            OperatorVerificationCode = ComputeTotp(adminSecret)
        }));
        enabled.RequireTwoFactor.ShouldBeTrue();
        enabled.TwoFactorEnforcedAt.ShouldNotBeNull();

        // No-op enable (already true) must NOT record a second TwoFactorPolicyChanged event.
        Clock.Advance(TimeSpan.FromSeconds(35));
        var noOp = await Run<IAuthenticationSettingsService, AuthenticationSettingsDto>(s => s.UpdateAsync(adminId, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = true,
            OperatorVerificationCode = ComputeTotp(adminSecret)
        }));
        noOp.TwoFactorPolicyVersion.ShouldBe(1);
        (await Run<IRepository, int>(r => r.CountAsync<Event>(e => e.Category == EventCategory.TwoFactorPolicyChanged))).ShouldBe(1);

        // Disable clears TwoFactorEnforcedAt and records an audit event describing the action.
        Clock.Advance(TimeSpan.FromSeconds(35));
        var disabled = await Run<IAuthenticationSettingsService, AuthenticationSettingsDto>(s => s.UpdateAsync(adminId, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = false,
            OperatorVerificationCode = ComputeTotp(adminSecret)
        }));
        disabled.RequireTwoFactor.ShouldBeFalse();
        disabled.TwoFactorEnforcedAt.ShouldBeNull();

        var events = await Run<IRepository, List<Event>>(r => r
            .QueryNoTracking<Event>(e => e.Category == EventCategory.TwoFactorPolicyChanged)
            .OrderBy(e => e.Id)
            .ToListAsync());
        events.Count.ShouldBe(2);
        var disableRefs = JsonSerializer.Deserialize<DocumentEventReferences>(events[1].ReferencesJson);
        disableRefs.DocumentType.ShouldBe(nameof(AuthenticationSettings));
        disableRefs.DocumentId.ShouldBe(AuthenticationSettings.SingletonId);
        var change = disableRefs.Changes.Single(c => c.Field == nameof(AuthenticationSettingsDto.RequireTwoFactor));
        change.OldValue.ShouldBe(bool.TrueString);
        change.NewValue.ShouldBe(bool.FalseString);
    }

    [Fact]
    public async Task ResetUserMfa_BlocksSelfResetAndRequiresAdministerSystemForAdminTarget()
    {
        var sysAdmin1 = await AddUserAsync("sysadmin-1");
        var sysAdmin2 = await AddUserAsync("sysadmin-2");
        var userEditor = await AddUserAsync("user-editor");
        var regularUser = await AddUserAsync("regular-user");

        await GrantPermissionAsync(sysAdmin1, Permission.AdministerSystem, Permission.UserEdit);
        await GrantPermissionAsync(sysAdmin2, Permission.AdministerSystem, Permission.UserEdit);
        await GrantPermissionAsync(userEditor, Permission.UserEdit);

        var sysAdmin1Secret = await EnrollSelfAsync(sysAdmin1);
        var sysAdmin2Secret = await EnrollSelfAsync(sysAdmin2);
        var editorSecret = await EnrollSelfAsync(userEditor);
        await EnrollSelfAsync(regularUser);

        // 1. Self-reset is blocked BEFORE consuming the operator's TOTP code.
        Clock.Advance(TimeSpan.FromSeconds(35));
        var selfCode = ComputeTotp(sysAdmin1Secret);
        await Should.ThrowAsync<MfaSelfResetNotAllowedException>(() =>
            Run<IMfaAccountManagementService>(s => s.ResetUserMfaAsync(sysAdmin1, new ResetUserMfaCommand
            {
                UserId = sysAdmin1,
                OperatorVerificationCode = selfCode
            })));

        // Because self-reset failed before consuming timestep, the same code can still reset another user.
        await Run<IMfaAccountManagementService>(s => s.ResetUserMfaAsync(sysAdmin1, new ResetUserMfaCommand
        {
            UserId = regularUser,
            OperatorVerificationCode = selfCode
        }));

        // 2. Non-AdministerSystem user editor CANNOT reset a SystemAdministrator's MFA.
        Clock.Advance(TimeSpan.FromSeconds(35));
        var editorCode = ComputeTotp(editorSecret);
        var denied = await Should.ThrowAsync<PermissionDeniedException>(() =>
            Run<IMfaAccountManagementService>(s => s.ResetUserMfaAsync(userEditor, new ResetUserMfaCommand
            {
                UserId = sysAdmin2,
                OperatorVerificationCode = editorCode
            })));
        denied.Permission.ShouldBe(Permission.AdministerSystem);

        var sysAdmin2StillEnabled = await Run<IRepository, bool>(r => r.AnyAsync<UserAccountMfa>(m => m.UserAccountId == sysAdmin2 && m.EnabledAt != null));
        sysAdmin2StillEnabled.ShouldBeTrue();

        // 3. Another SystemAdministrator CAN reset sysAdmin2's MFA.
        Clock.Advance(TimeSpan.FromSeconds(35));
        await Run<IMfaAccountManagementService>(s => s.ResetUserMfaAsync(sysAdmin1, new ResetUserMfaCommand
        {
            UserId = sysAdmin2,
            OperatorVerificationCode = ComputeTotp(sysAdmin1Secret)
        }));
        var sysAdmin2EnabledAfter = await Run<IRepository, bool>(r => r.AnyAsync<UserAccountMfa>(m => m.UserAccountId == sysAdmin2 && m.EnabledAt != null));
        sysAdmin2EnabledAfter.ShouldBeFalse();
    }

    [Fact]
    public async Task AnonymousEnrollmentAndRecoveryCode_AttributeActualUserInAuditEvents()
    {
        var userId = await AddUserAsync("audit-alice");
        var user = await Run<IRepository, UserAccount>(r => r.QueryNoTracking<UserAccount>(u => u.Id == userId).SingleAsync());

        var enrollChallenge = await Run<IMfaChallengeStore, IssuedMfaChallenge>(s =>
            s.CreateAsync(userId, MfaChallengePurposes.Enrollment));
        var setup = await Run<IMfaEnrollmentService, MfaEnrollmentSetupDto>(s =>
            s.StartEnrollmentAsync(new StartMfaEnrollmentCommand { ChallengeToken = enrollChallenge.RawToken }));
        var confirm = await Run<IMfaEnrollmentService, MfaEnrollmentConfirmData>(s =>
            s.ConfirmEnrollmentAsync(new ConfirmMfaEnrollmentCommand
            {
                ChallengeToken = enrollChallenge.RawToken,
                Code = ComputeTotp(setup.ManualEntryKey)
            }));

        var enrollEvent = await Run<IRepository, Event>(r => r
            .QueryNoTracking<Event>(e => e.DocumentId == userId && e.Category == EventCategory.UserTwoFactorEnrolled)
            .SingleAsync());
        enrollEvent.UserId.ShouldBe(userId);
        enrollEvent.Username.ShouldBe(user.UserName);

        var loginChallenge = await Run<IMfaChallengeStore, IssuedMfaChallenge>(s =>
            s.CreateAsync(userId, MfaChallengePurposes.LoginVerify));
        await Run<IMfaLoginChallengeService, LoginResponseData>(s =>
            s.VerifyLoginChallengeAsync(new VerifyMfaChallengeCommand
            {
                ChallengeToken = loginChallenge.RawToken,
                RecoveryCode = confirm.RecoveryCodes[0]
            }));

        var recoveryEvent = await Run<IRepository, Event>(r => r
            .QueryNoTracking<Event>(e => e.DocumentId == userId && e.Category == EventCategory.UserRecoveryCodeUsed)
            .SingleAsync());
        recoveryEvent.UserId.ShouldBe(userId);
        recoveryEvent.Username.ShouldBe(user.UserName);

        foreach (var recorded in new[] { enrollEvent, recoveryEvent })
        {
            recorded.EstablishedWith.ShouldBe(EventIdentityEstablishedWith.SignInChallenge);
            recorded.ApiKeyId.ShouldBeNull();
            recorded.Origin.ShouldBe(CallerOrigin.None);
        }

        var history = await Run<IEventService, GetEventsResponseData>(events =>
            events.GetEventsAsync(new GetEventsRequest { SpaceId = 0, DocumentId = userId }));
        history.Events.Count.ShouldBe(2);
        history.Events.ShouldAllBe(e => e.EstablishedWithName == "Sign-in challenge" && e.ApiKeyHint == null);
    }

    [Fact]
    public async Task VerifyLoginChallenge_EmptyOrBothCodes_DoesNotBurnChallengeAttemptOrRateLimit()
    {
        await Run<IRepository>(r => r.ExecuteDeleteAsync<MfaRateLimit>(_ => true));

        var userId = await AddUserAsync("empty-submit");
        await EnrollSelfAsync(userId);
        var challenge = await Run<IMfaChallengeStore, IssuedMfaChallenge>(s =>
            s.CreateAsync(userId, MfaChallengePurposes.LoginVerify));

        await Should.ThrowAsync<MfaVerificationFailedException>(() =>
            Run<IMfaLoginChallengeService, LoginResponseData>(s => s.VerifyLoginChallengeAsync(new VerifyMfaChallengeCommand
            {
                ChallengeToken = challenge.RawToken,
                Code = null,
                RecoveryCode = null
            })));

        await Should.ThrowAsync<MfaVerificationFailedException>(() =>
            Run<IMfaLoginChallengeService, LoginResponseData>(s => s.VerifyLoginChallengeAsync(new VerifyMfaChallengeCommand
            {
                ChallengeToken = challenge.RawToken,
                Code = "123456",
                RecoveryCode = "ABCD-1234"
            })));

        var stored = await Run<IRepository, MfaAuthChallenge>(r =>
            r.QueryNoTracking<MfaAuthChallenge>(c => c.Id == challenge.ChallengeId).SingleAsync());
        stored.FailedAttempts.ShouldBe(0);
        (await Run<IRepository, int>(r => r.CountAsync<MfaRateLimit>(_ => true))).ShouldBe(0);
    }

    [Fact]
    public async Task DisableSelf_ConcurrentPolicyEnable_BlocksOnForShareAndRollsBackTimestep()
    {
        await ResetGlobalSettingsAsync();
        await Run<SquidDbContext>(db => db.Database.ExecuteSqlRawAsync(
            "INSERT INTO authentication_settings (id, require_two_factor, two_factor_policy_version) VALUES (1, false, 0) ON CONFLICT (id) DO NOTHING"));

        var aliceId = await AddUserAsync("toctou-alice", plainPassword: "CurrentPassword123!");
        var aliceSecret = await EnrollSelfAsync(aliceId, "CurrentPassword123!");
        var timestepBefore = await Run<IRepository, long?>(r => r
            .QueryNoTracking<UserAccountMfa>(m => m.UserAccountId == aliceId)
            .Select(m => m.LastAcceptedTimestep)
            .SingleAsync());

        Clock.Advance(TimeSpan.FromSeconds(35));
        var disableCode = ComputeTotp(aliceSecret);

        await using var adminConn = await OpenConnectionAsync();
        await using var adminTx = await adminConn.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand("UPDATE authentication_settings SET require_two_factor = true, two_factor_policy_version = 1 WHERE id = 1", adminConn, adminTx))
            await cmd.ExecuteNonQueryAsync();

        var disableTask = Run<IMfaAccountManagementService>(s => s.DisableSelfAsync(aliceId, new DisableSelfMfaCommand
        {
            CurrentPassword = "CurrentPassword123!",
            Code = disableCode
        }));

        await WaitForBlockedQueriesAsync(adminConn, adminTx, "%authentication_settings%FOR SHARE%");
        disableTask.IsCompleted.ShouldBeFalse();

        await adminTx.CommitAsync();

        await Should.ThrowAsync<MfaDisableForbiddenByPolicyException>(() => disableTask);

        var mfaAfter = await Run<IRepository, UserAccountMfa>(r => r
            .QueryNoTracking<UserAccountMfa>(m => m.UserAccountId == aliceId)
            .SingleAsync());
        mfaAfter.EnabledAt.ShouldNotBeNull();
        mfaAfter.LastAcceptedTimestep.ShouldBe(timestepBefore);
    }

    [Fact]
    public async Task ResetUserMfa_DoesNotClobberConcurrentUserReEnable()
    {
        var adminId = await AddUserAsync("reset-admin-nocl");
        var adminSecret = await EnrollSelfAsync(adminId);
        var targetId = await AddUserAsync("reset-target-nocl");
        await EnrollSelfAsync(targetId);

        await Run<IRepository>(r => r.ExecuteUpdateAsync<UserAccount>(u => u.Id == targetId,
            s => s.SetProperty(u => u.IsDisabled, true).SetProperty(u => u.SignInVersion, 2)));

        // The reset reads the disabled snapshot, then waits for the concurrent re-enable to commit.
        await using var connection = await OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand("UPDATE user_account SET is_disabled = false WHERE id = @id", connection, transaction))
        {
            cmd.Parameters.AddWithValue("id", targetId);
            (await cmd.ExecuteNonQueryAsync()).ShouldBe(1);
        }

        Clock.Advance(TimeSpan.FromSeconds(35));
        var reset = Run<IMfaAccountManagementService>(s => s.ResetUserMfaAsync(adminId, new ResetUserMfaCommand
        {
            UserId = targetId,
            OperatorVerificationCode = ComputeTotp(adminSecret)
        }));
        await WaitForBlockedQueriesAsync(connection, transaction, "%user_account%FOR NO KEY UPDATE%");
        await transaction.CommitAsync();
        await reset;

        var reloaded = await Run<IRepository, UserAccount>(r => r.QueryNoTracking<UserAccount>(u => u.Id == targetId).SingleAsync());
        reloaded.IsDisabled.ShouldBeFalse();
        reloaded.SignInVersion.ShouldBe(3);
        reloaded.LastModifiedBy.ShouldBe(adminId);
        (await Run<IRepository, bool>(r => r.AnyAsync<UserAccountMfa>(m => m.UserAccountId == targetId && m.EnabledAt != null))).ShouldBeFalse();
    }

    [Fact]
    public async Task StartEnrollment_ConcurrentFirstInserts_ReturnTheSameUsableSetup()
    {
        var userId = await AddUserAsync("parallel-start");
        var challenge = await Run<IMfaChallengeStore, IssuedMfaChallenge>(s => s.CreateAsync(userId, MfaChallengePurposes.Enrollment));
        Task<MfaEnrollmentSetupDto> StartAsync() => Run<IMfaEnrollmentService, MfaEnrollmentSetupDto>(s =>
            s.StartEnrollmentAsync(new StartMfaEnrollmentCommand { ChallengeToken = challenge.RawToken }));

        // Allow both reads to observe a missing row, then release the two competing inserts.
        await using var connection = await OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using (var cmd = new NpgsqlCommand("LOCK TABLE user_account_mfa IN SHARE MODE", connection, transaction))
            await cmd.ExecuteNonQueryAsync();

        var starts = Task.WhenAll(StartAsync(), StartAsync());
        await WaitForBlockedQueriesAsync(connection, transaction, "%INSERT INTO user_account_mfa%", expected: 2);
        await transaction.CommitAsync();

        var results = await starts;
        results[0].ManualEntryKey.ShouldNotBeNullOrEmpty();
        results[1].ManualEntryKey.ShouldBe(results[0].ManualEntryKey);
        results[1].OtpAuthUri.ShouldBe(results[0].OtpAuthUri);
        var confirmed = await Run<IMfaEnrollmentService, MfaEnrollmentConfirmData>(s =>
            s.ConfirmEnrollmentAsync(new ConfirmMfaEnrollmentCommand
            {
                ChallengeToken = challenge.RawToken,
                Code = ComputeTotp(results[0].ManualEntryKey)
            }));
        confirmed.Stage.ShouldBe(LoginStages.Authenticated);
    }

    [Fact]
    public async Task AcquireAttempt_ConcurrentBurst_StrictlyCapsAtMaxAttempts()
    {
        var setting = new TwoFactorAuthenticationSetting
        {
            RateLimitWindowSeconds = 120,
            RateLimitBlockSeconds = 60,
            RateLimitMaxAccountAttempts = 5,
            RateLimitMaxIpAttempts = 50
        };
        var account = $"user:burst-{Guid.NewGuid():N}";
        var startGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var tasks = Enumerable.Range(0, 20).Select(async _ =>
        {
            await startGate.Task;
            try
            {
                await Run<IMfaRateLimiter>(l => l.AcquireAttemptAsync(account, null), b => b.RegisterInstance(setting));
                return true;
            }
            catch (MfaRateLimitedException)
            {
                return false;
            }
        }).ToArray();

        startGate.SetResult();
        var outcomes = await Task.WhenAll(tasks);

        outcomes.Count(allowed => allowed).ShouldBe(5);
        outcomes.Count(allowed => !allowed).ShouldBe(15);

        // Rejected requests must not consume slots. Refunding one reservation admits exactly one more.
        await Run<IMfaRateLimiter>(async limiter =>
        {
            await limiter.RefundAttemptAsync(account, null);
            await limiter.AcquireAttemptAsync(account, null);
            var blocked = await Should.ThrowAsync<MfaRateLimitedException>(() => limiter.AcquireAttemptAsync(account, null));
            blocked.RetryAfterSeconds.ShouldBe(setting.RateLimitBlockSeconds);
        }, b => b.RegisterInstance(setting));
    }

    [Fact]
    public async Task FactorVerification_NonVerificationConflicts_RefundRateLimitSlotsInsteadOfLockingUser()
    {
        var userId = await AddUserAsync("refund-conflict-user");
        var secret = await EnrollSelfAsync(userId);
        var setting = new TwoFactorAuthenticationSetting
        {
            RateLimitWindowSeconds = 120,
            RateLimitBlockSeconds = 60,
            RateLimitMaxAccountAttempts = 3,
            RateLimitMaxIpAttempts = 30
        };
        var clientIp = "203.0.113.88";

        // Repeat 4 post-verification policy conflicts (exceeding RateLimitMaxAccountAttempts=3):
        // each valid TOTP verification that hits a non-verification conflict must refund its slot.
        for (var i = 0; i < 4; i++)
        {
            Clock.Advance(TimeSpan.FromSeconds(35));
            await Should.ThrowAsync<MfaDisableForbiddenByPolicyException>(() =>
                Run<IMfaFactorVerificationService>(s =>
                    s.ExecuteWithVerifiedActiveFactorAsync(userId, ComputeTotp(secret), _ =>
                        Task.FromException(new MfaDisableForbiddenByPolicyException())),
                    b =>
                    {
                        b.RegisterInstance(setting);
                        b.RegisterInstance<IMfaClientIpResolver>(new FixedIpResolver(clientIp));
                    }));
        }

        // Next valid verification still succeeds immediately (not locked out with 429).
        Clock.Advance(TimeSpan.FromSeconds(35));
        var executed = false;
        await Run<IMfaFactorVerificationService>(s =>
            s.ExecuteWithVerifiedActiveFactorAsync(userId, ComputeTotp(secret), _ =>
            {
                executed = true;
                return Task.CompletedTask;
            }),
            b =>
            {
                b.RegisterInstance(setting);
                b.RegisterInstance<IMfaClientIpResolver>(new FixedIpResolver(clientIp));
            });

        executed.ShouldBeTrue();
    }

    [Fact]
    public async Task PerUserIncludeAndExcludePolicy_EnforcesPrecedenceAcrossLoginDisableSessionAndAuditOnPostgres()
    {
        await Run<IRepository>(async repo =>
        {
            await repo.ExecuteDeleteAsync<UserTwoFactorPolicy>(_ => true);
            await repo.ExecuteDeleteAsync<AuthenticationSettings>(_ => true);
        });

        var adminId = await AddUserAsync("policy-override-admin");
        var includedId = await AddUserAsync("policy-override-included", plainPassword: "IncludedPassword123!");
        var excludedId = await AddUserAsync("policy-override-excluded", plainPassword: "ExcludedPassword123!");
        var normalId = await AddUserAsync("policy-override-normal");

        var adminSecret = await EnrollSelfAsync(adminId);
        var includedSecret = await EnrollSelfAsync(includedId, "IncludedPassword123!");
        var excludedSecret = await EnrollSelfAsync(excludedId, "ExcludedPassword123!");

        // 1) Global OFF + IncludedUserIds=[includedId], ExcludedUserIds=[excludedId]
        Clock.Advance(TimeSpan.FromSeconds(35));
        var updatedOff = await Run<IAuthenticationSettingsService, AuthenticationSettingsDto>(s => s.UpdateAsync(adminId, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = false,
            IncludedUserIds = [includedId],
            ExcludedUserIds = [excludedId],
            OperatorVerificationCode = ComputeTotp(adminSecret)
        }));

        updatedOff.RequireTwoFactor.ShouldBeFalse();
        updatedOff.IncludedUserIds.ShouldBe([includedId]);
        updatedOff.ExcludedUserIds.ShouldBe([excludedId]);

        // Included user: RequiredByPolicy=true and cannot disable self even though global is OFF.
        var includedStatus = await Run<IMfaAccountManagementService, MfaStatusDto>(s => s.GetMyStatusAsync(includedId));
        includedStatus.RequiredByPolicy.ShouldBeTrue();
        await Should.ThrowAsync<MfaDisableForbiddenByPolicyException>(() => Run<IMfaAccountManagementService>(s => s.DisableSelfAsync(includedId, new DisableSelfMfaCommand
        {
            CurrentPassword = "IncludedPassword123!",
            Code = ComputeTotp(includedSecret)
        })));

        // Normal user (not enrolled, not included): login succeeds directly when global is OFF.
        var normalUser = await Run<IRepository, UserAccount>(r => r.QueryNoTracking<UserAccount>(u => u.Id == normalId).SingleAsync());
        var normalLoginOff = await Run<IMfaLoginChallengeService, LoginResponseData>(s => s.EvaluatePostPasswordLoginAsync(normalUser));
        normalLoginOff.Stage.ShouldBe(LoginStages.Authenticated);

        // 2) Turn Global ON while keeping ExcludedUserIds=[excludedId] (omitting lists preserves overrides).
        Clock.Advance(TimeSpan.FromSeconds(35));
        var updatedOn = await Run<IAuthenticationSettingsService, AuthenticationSettingsDto>(s => s.UpdateAsync(adminId, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = true,
            OperatorVerificationCode = ComputeTotp(adminSecret)
        }));

        updatedOn.RequireTwoFactor.ShouldBeTrue();
        updatedOn.IncludedUserIds.ShouldBe([includedId]);
        updatedOn.ExcludedUserIds.ShouldBe([excludedId]);

        // Excluded user: RequiredByPolicy=false even though global is ON, can disable self-enrolled 2FA, and then logs in without 2FA.
        var excludedStatus = await Run<IMfaAccountManagementService, MfaStatusDto>(s => s.GetMyStatusAsync(excludedId));
        excludedStatus.RequiredByPolicy.ShouldBeFalse();

        Clock.Advance(TimeSpan.FromSeconds(35));
        await Run<IMfaAccountManagementService>(s => s.DisableSelfAsync(excludedId, new DisableSelfMfaCommand
        {
            CurrentPassword = "ExcludedPassword123!",
            Code = ComputeTotp(excludedSecret)
        }));

        var excludedUser = await Run<IRepository, UserAccount>(r => r.QueryNoTracking<UserAccount>(u => u.Id == excludedId).SingleAsync());
        var excludedLoginOn = await Run<IMfaLoginChallengeService, LoginResponseData>(s => s.EvaluatePostPasswordLoginAsync(excludedUser));
        excludedLoginOn.Stage.ShouldBe(LoginStages.Authenticated);

        // Normal user (not excluded): forced into enrollment when global is ON.
        var normalLoginOn = await Run<IMfaLoginChallengeService, LoginResponseData>(s => s.EvaluatePostPasswordLoginAsync(normalUser));
        normalLoginOn.Stage.ShouldBe(LoginStages.EnrollmentRequired);

        // 3) Move excludedId into IncludedUserIds while turning Global OFF -> immediately forced into enrollment!
        Clock.Advance(TimeSpan.FromSeconds(35));
        var moved = await Run<IAuthenticationSettingsService, AuthenticationSettingsDto>(s => s.UpdateAsync(adminId, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = false,
            IncludedUserIds = [excludedId],
            ExcludedUserIds = [],
            OperatorVerificationCode = ComputeTotp(adminSecret)
        }));

        moved.RequireTwoFactor.ShouldBeFalse();
        moved.IncludedUserIds.ShouldBe([excludedId]);
        moved.ExcludedUserIds.ShouldBeEmpty();

        var movedLogin = await Run<IMfaLoginChallengeService, LoginResponseData>(s => s.EvaluatePostPasswordLoginAsync(excludedUser));
        movedLogin.Stage.ShouldBe(LoginStages.EnrollmentRequired);

        // Cleanup so subsequent tests in the shared database are unaffected.
        Clock.Advance(TimeSpan.FromSeconds(35));
        await Run<IAuthenticationSettingsService, AuthenticationSettingsDto>(s => s.UpdateAsync(adminId, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = false,
            IncludedUserIds = [],
            ExcludedUserIds = [],
            OperatorVerificationCode = ComputeTotp(adminSecret)
        }));
    }

    [Fact]
    public async Task EnrollmentPendingSecret_TwoLoginsReceiveDifferentSecrets_AndPriorSecretCannotVerifyVictimAccount()
    {
        var userId = await AddUserAsync("two-login-enrollment");
        var user = await Run<IRepository, UserAccount>(r => r.QueryNoTracking<UserAccount>(u => u.Id == userId).SingleAsync());

        // Require 2FA for this user via include override so login issues an enrollment challenge.
        await Run<IRepository, IUnitOfWork>(async (repo, uow) =>
        {
            await repo.InsertAsync(new UserTwoFactorPolicy { UserAccountId = userId, PolicyMode = TwoFactorPolicyModes.Include });
            await uow.SaveChangesAsync();
        });

        // Login #1 (attacker with leaked password) starts enrollment and captures secret #1.
        var login1 = await Run<IMfaLoginChallengeService, LoginResponseData>(s => s.EvaluatePostPasswordLoginAsync(user));
        login1.Stage.ShouldBe(LoginStages.EnrollmentRequired);
        var setup1 = await Run<IMfaEnrollmentService, MfaEnrollmentSetupDto>(s => s.StartEnrollmentAsync(new StartMfaEnrollmentCommand
        {
            ChallengeToken = login1.ChallengeToken,
            FactorType = MfaFactorTypes.Totp
        }));

        // Login #2 (victim) starts enrollment shortly after -> MUST receive a different secret!
        var login2 = await Run<IMfaLoginChallengeService, LoginResponseData>(s => s.EvaluatePostPasswordLoginAsync(user));
        login2.Stage.ShouldBe(LoginStages.EnrollmentRequired);
        var setup2 = await Run<IMfaEnrollmentService, MfaEnrollmentSetupDto>(s => s.StartEnrollmentAsync(new StartMfaEnrollmentCommand
        {
            ChallengeToken = login2.ChallengeToken,
            FactorType = MfaFactorTypes.Totp
        }));
        setup2.ManualEntryKey.ShouldNotBe(setup1.ManualEntryKey);

        // Retrying StartEnrollment with the SAME login2 challenge is still idempotent.
        var setup2Retry = await Run<IMfaEnrollmentService, MfaEnrollmentSetupDto>(s => s.StartEnrollmentAsync(new StartMfaEnrollmentCommand
        {
            ChallengeToken = login2.ChallengeToken,
            FactorType = MfaFactorTypes.Totp
        }));
        setup2Retry.ManualEntryKey.ShouldBe(setup2.ManualEntryKey);

        // Victim confirms with secret #2.
        await Run<IMfaEnrollmentService, MfaEnrollmentConfirmData>(s => s.ConfirmEnrollmentAsync(new ConfirmMfaEnrollmentCommand
        {
            ChallengeToken = login2.ChallengeToken,
            Code = ComputeTotp(setup2.ManualEntryKey)
        }));

        // Attacker tries to sign in using secret #1 -> rejected!
        Clock.Advance(TimeSpan.FromSeconds(35));
        var attackerLogin = await Run<IMfaLoginChallengeService, LoginResponseData>(s => s.EvaluatePostPasswordLoginAsync(user));
        attackerLogin.Stage.ShouldBe(LoginStages.MfaRequired);
        await Should.ThrowAsync<MfaVerificationFailedException>(() => Run<IMfaLoginChallengeService, LoginResponseData>(s =>
            s.VerifyLoginChallengeAsync(new VerifyMfaChallengeCommand
            {
                ChallengeToken = attackerLogin.ChallengeToken,
                Code = ComputeTotp(setup1.ManualEntryKey)
            })));

        await Run<IRepository>(r => r.ExecuteDeleteAsync<UserTwoFactorPolicy>(p => p.UserAccountId == userId));
    }

    [Fact]
    public async Task AnonymousInvalidTokenFlood_FromSharedProxyIp_DoesNotBlockPasswordVerifiedSignInOrAdminPolicyChange()
    {
        var setting = new TwoFactorAuthenticationSetting
        {
            RateLimitWindowSeconds = 300,
            RateLimitBlockSeconds = 120,
            RateLimitMaxAccountAttempts = 10,
            RateLimitMaxIpAttempts = 5
        };
        var sharedIngressIp = $"198.51.100.{Random.Shared.Next(10, 240)}";
        var ipResolver = new FixedIpResolver(sharedIngressIp);

        void Register(ContainerBuilder b)
        {
            b.RegisterInstance(setting);
            b.RegisterInstance(ipResolver).As<IMfaClientIpResolver>();
            b.RegisterInstance(new RecordingCacheManager()).As<ICacheManager>();
        }

        var victimId = await AddUserAsync("ingress-victim");
        var victimSecret = await EnrollSelfAsync(victimId);
        var victimUser = await Run<IRepository, UserAccount>(r => r.QueryNoTracking<UserAccount>(u => u.Id == victimId).SingleAsync());

        // Unauthenticated attacker floods 5 garbage tokens from the shared ingress IP -> 6th garbage token is blocked (429).
        await Run<IMfaEnrollmentService, IMfaLoginChallengeService>(async (enrollment, loginChallenge) =>
        {
            for (var i = 0; i < 5; i++)
            {
                await Should.ThrowAsync<MfaChallengeInvalidException>(() =>
                    loginChallenge.VerifyLoginChallengeAsync(new VerifyMfaChallengeCommand { ChallengeToken = $"garbage-{i}", Code = "123456" }));
            }

            await Should.ThrowAsync<MfaRateLimitedException>(() =>
                enrollment.StartEnrollmentAsync(new StartMfaEnrollmentCommand { ChallengeToken = "garbage-blocked" }));
        }, Register);

        // Victim behind the EXACT SAME ingress IP signs in with password and verifies their valid challenge -> MUST succeed!
        Clock.Advance(TimeSpan.FromSeconds(35));
        await Run<IMfaLoginChallengeService, IAuthenticationSettingsService>(async (loginChallenge, authSettings) =>
        {
            var challenge = await loginChallenge.EvaluatePostPasswordLoginAsync(victimUser);
            challenge.Stage.ShouldBe(LoginStages.MfaRequired);

            var verified = await loginChallenge.VerifyLoginChallengeAsync(new VerifyMfaChallengeCommand
            {
                ChallengeToken = challenge.ChallengeToken,
                Code = ComputeTotp(victimSecret)
            });
            verified.Stage.ShouldBe(LoginStages.Authenticated);

            // Admin operation from the same shared ingress IP is also unaffected by the anonymous invalid-token flood.
            Clock.Advance(TimeSpan.FromSeconds(35));
            var updated = await authSettings.UpdateAsync(victimId, new UpdateAuthenticationSettingsCommand
            {
                RequireTwoFactor = false,
                OperatorVerificationCode = ComputeTotp(victimSecret)
            });
            updated.RequireTwoFactor.ShouldBeFalse();
        }, Register);
    }

    [Fact]
    public async Task RateLimiter_ConsecutiveAccountLockouts_EscalateWithExponentialBackoffAndEmitAuditEvent()
    {
        var setting = new TwoFactorAuthenticationSetting
        {
            RateLimitWindowSeconds = 300,
            RateLimitBlockSeconds = 60,
            RateLimitMaxAccountAttempts = 3,
            RateLimitMaxIpAttempts = 60
        };
        var ipResolver = new FixedIpResolver($"203.0.113.{Random.Shared.Next(10, 240)}");
        void Register(ContainerBuilder b)
        {
            b.RegisterInstance(setting);
            b.RegisterInstance(ipResolver).As<IMfaClientIpResolver>();
            b.RegisterInstance(new RecordingCacheManager()).As<ICacheManager>();
        }

        var userId = await AddUserAsync("backoff-target");
        var secret = await EnrollSelfAsync(userId);
        var user = await Run<IRepository, UserAccount>(r => r.QueryNoTracking<UserAccount>(u => u.Id == userId).SingleAsync());

        // Cycle 1: 3 wrong codes -> blocked for 60s (1x base), audit event #1 emitted with ConsecutiveBlocks=1.
        var login1 = await Run<IMfaLoginChallengeService, LoginResponseData>(s => s.EvaluatePostPasswordLoginAsync(user), Register);
        for (var i = 0; i < 3; i++)
        {
            await Should.ThrowAsync<MfaVerificationFailedException>(() => Run<IMfaLoginChallengeService, LoginResponseData>(s =>
                s.VerifyLoginChallengeAsync(new VerifyMfaChallengeCommand
                {
                    ChallengeToken = login1.ChallengeToken,
                    Code = ComputeWrongTotp(secret)
                }), Register));
        }

        var firstBlock = await Should.ThrowAsync<MfaRateLimitedException>(() => Run<IMfaLoginChallengeService, LoginResponseData>(s =>
            s.EvaluatePostPasswordLoginAsync(user), Register));
        firstBlock.RetryAfterSeconds.ShouldBeInRange(55, 60);

        // Wait 65s for Cycle 1 block to expire; PurgeExpiredAsync must NOT delete backoff history within 24h!
        Clock.Advance(TimeSpan.FromSeconds(65));
        await Run<IMfaRateLimiter>(l => l.PurgeExpiredAsync(), Register);

        // Cycle 2: 3 more wrong codes -> blocked for 120s (2x base), audit event #2 emitted with ConsecutiveBlocks=2.
        var login2 = await Run<IMfaLoginChallengeService, LoginResponseData>(s => s.EvaluatePostPasswordLoginAsync(user), Register);
        for (var i = 0; i < 3; i++)
        {
            await Should.ThrowAsync<MfaVerificationFailedException>(() => Run<IMfaLoginChallengeService, LoginResponseData>(s =>
                s.VerifyLoginChallengeAsync(new VerifyMfaChallengeCommand
                {
                    ChallengeToken = login2.ChallengeToken,
                    Code = ComputeWrongTotp(secret)
                }), Register));
        }

        var secondBlock = await Should.ThrowAsync<MfaRateLimitedException>(() => Run<IMfaLoginChallengeService, LoginResponseData>(s =>
            s.EvaluatePostPasswordLoginAsync(user), Register));
        secondBlock.RetryAfterSeconds.ShouldBeInRange(115, 120);

        var lockoutEvents = await Run<IRepository, List<Event>>(r => r
            .QueryNoTracking<Event>(e => e.DocumentId == userId && e.Category == EventCategory.UserTwoFactorRateLimited)
            .OrderBy(e => e.Id)
            .ToListAsync());
        lockoutEvents.Count.ShouldBe(2);
        var firstRefs = JsonSerializer.Deserialize<DocumentEventReferences>(lockoutEvents[0].ReferencesJson);
        var secondRefs = JsonSerializer.Deserialize<DocumentEventReferences>(lockoutEvents[1].ReferencesJson);
        firstRefs.Changes.ShouldContain(c => c.Field == "ConsecutiveBlocks" && c.NewValue == "1");
        secondRefs.Changes.ShouldContain(c => c.Field == "ConsecutiveBlocks" && c.NewValue == "2");

        // After Cycle 2 expires, a valid code resets consecutive_blocks back to 0.
        Clock.Advance(TimeSpan.FromSeconds(125));
        var login3 = await Run<IMfaLoginChallengeService, LoginResponseData>(s => s.EvaluatePostPasswordLoginAsync(user), Register);
        var verified = await Run<IMfaLoginChallengeService, LoginResponseData>(s =>
            s.VerifyLoginChallengeAsync(new VerifyMfaChallengeCommand
            {
                ChallengeToken = login3.ChallengeToken,
                Code = ComputeTotp(secret)
            }), Register);
        verified.Stage.ShouldBe(LoginStages.Authenticated);

        // Next cycle after reset starts back at 60s (1x base).
        Clock.Advance(TimeSpan.FromSeconds(35));
        var login4 = await Run<IMfaLoginChallengeService, LoginResponseData>(s => s.EvaluatePostPasswordLoginAsync(user), Register);
        for (var i = 0; i < 3; i++)
        {
            await Should.ThrowAsync<MfaVerificationFailedException>(() => Run<IMfaLoginChallengeService, LoginResponseData>(s =>
                s.VerifyLoginChallengeAsync(new VerifyMfaChallengeCommand
                {
                    ChallengeToken = login4.ChallengeToken,
                    Code = ComputeWrongTotp(secret)
                }), Register));
        }

        var postResetBlock = await Should.ThrowAsync<MfaRateLimitedException>(() => Run<IMfaLoginChallengeService, LoginResponseData>(s =>
            s.EvaluatePostPasswordLoginAsync(user), Register));
        postResetBlock.RetryAfterSeconds.ShouldBeInRange(55, 60);
    }

    [Fact]
    public async Task RateLimiter_CapsBackoffAtOneHour_AndAdminMfaOrPasswordResetClearsLockout()
    {
        var setting = new TwoFactorAuthenticationSetting
        {
            RateLimitWindowSeconds = 300,
            RateLimitBlockSeconds = 1200, // 20m -> 40m -> capped at 60m (3600s), never 86400s
            RateLimitMaxAccountAttempts = 3,
            RateLimitMaxIpAttempts = 60
        };
        var ipResolver = new FixedIpResolver($"203.0.113.{Random.Shared.Next(10, 240)}");
        void Register(ContainerBuilder b)
        {
            b.RegisterInstance(setting);
            b.RegisterInstance(ipResolver).As<IMfaClientIpResolver>();
            b.RegisterInstance(new RecordingCacheManager()).As<ICacheManager>();
        }

        var adminId = await AddUserAsync("unlock-admin");
        await GrantPermissionAsync(adminId, Permission.UserEdit, Permission.AdministerSystem);
        var adminSecret = await EnrollSelfAsync(adminId);

        var victimId = await AddUserAsync("unlock-victim");
        var victimSecret = await EnrollSelfAsync(victimId);
        var victim = await Run<IRepository, UserAccount>(r => r.QueryNoTracking<UserAccount>(u => u.Id == victimId).SingleAsync());

        // Escalate 3 lockout cycles: 1200s -> 2400s -> capped at 3600s (1 hour).
        var expectedDurations = new[] { 1200, 2400, 3600 };
        foreach (var expected in expectedDurations)
        {
            var login = await Run<IMfaLoginChallengeService, LoginResponseData>(s => s.EvaluatePostPasswordLoginAsync(victim), Register);
            for (var i = 0; i < 3; i++)
            {
                await Should.ThrowAsync<MfaVerificationFailedException>(() => Run<IMfaLoginChallengeService, LoginResponseData>(s =>
                    s.VerifyLoginChallengeAsync(new VerifyMfaChallengeCommand
                    {
                        ChallengeToken = login.ChallengeToken,
                        Code = ComputeWrongTotp(victimSecret)
                    }), Register));
            }

            var blocked = await Should.ThrowAsync<MfaRateLimitedException>(() => Run<IMfaLoginChallengeService, LoginResponseData>(s =>
                s.EvaluatePostPasswordLoginAsync(victim), Register));
            blocked.RetryAfterSeconds.ShouldBeInRange(expected - 5, expected);

            if (expected < 3600)
                Clock.Advance(TimeSpan.FromSeconds(expected + 5));
        }

        // 1. While locked for 3600s, admin resets victim's 2FA -> lockout is immediately cleared!
        Clock.Advance(TimeSpan.FromSeconds(35));
        await Run<IMfaAccountManagementService>(s => s.ResetUserMfaAsync(adminId, new ResetUserMfaCommand
        {
            UserId = victimId,
            OperatorVerificationCode = ComputeTotp(adminSecret)
        }), Register);

        var postMfaReset = await Run<IMfaLoginChallengeService, LoginResponseData>(s => s.EvaluatePostPasswordLoginAsync(victim), Register);
        postMfaReset.Stage.ShouldBe(LoginStages.Authenticated);

        // 2. Re-enroll victim, lock them out again, then admin resets victim's password -> lockout is immediately cleared!
        victimSecret = await EnrollSelfAsync(victimId);
        victim = await Run<IRepository, UserAccount>(r => r.QueryNoTracking<UserAccount>(u => u.Id == victimId).SingleAsync());
        var loginBeforePwdReset = await Run<IMfaLoginChallengeService, LoginResponseData>(s => s.EvaluatePostPasswordLoginAsync(victim), Register);
        for (var i = 0; i < 3; i++)
        {
            await Should.ThrowAsync<MfaVerificationFailedException>(() => Run<IMfaLoginChallengeService, LoginResponseData>(s =>
                s.VerifyLoginChallengeAsync(new VerifyMfaChallengeCommand
                {
                    ChallengeToken = loginBeforePwdReset.ChallengeToken,
                    Code = ComputeWrongTotp(victimSecret)
                }), Register));
        }

        await Should.ThrowAsync<MfaRateLimitedException>(() => Run<IMfaLoginChallengeService, LoginResponseData>(s =>
            s.EvaluatePostPasswordLoginAsync(victim), Register));

        await Run<IAccountService, ChangePasswordResponseData>(s =>
            s.ChangePasswordAsync(victimId, currentPassword: null, newPassword: "AdminResetPassword123!", isSelf: false), Register);

        victim = await Run<IRepository, UserAccount>(r => r.QueryNoTracking<UserAccount>(u => u.Id == victimId).SingleAsync());
        var postPwdReset = await Run<IMfaLoginChallengeService, LoginResponseData>(s => s.EvaluatePostPasswordLoginAsync(victim), Register);
        postPwdReset.Stage.ShouldBe(LoginStages.PasswordChangeRequired);
    }

    [Fact]
    public async Task RateLimiter_SlowGuessingAcrossMultipleShortWindows_StillTriggersLockoutAndAudit()
    {
        var setting = new TwoFactorAuthenticationSetting
        {
            RateLimitWindowSeconds = 300,
            RateLimitBlockSeconds = 60,
            RateLimitMaxAccountAttempts = 3,
            RateLimitMaxIpAttempts = 60
        };
        var ipResolver = new FixedIpResolver($"203.0.113.{Random.Shared.Next(10, 240)}");
        void Register(ContainerBuilder b)
        {
            b.RegisterInstance(setting);
            b.RegisterInstance(ipResolver).As<IMfaClientIpResolver>();
            b.RegisterInstance(new RecordingCacheManager()).As<ICacheManager>();
        }

        var userId = await AddUserAsync("slow-guess-target");
        var secret = await EnrollSelfAsync(userId);
        var user = await Run<IRepository, UserAccount>(r => r.QueryNoTracking<UserAccount>(u => u.Id == userId).SingleAsync());

        // Attempt 1 & 2 (just below max=3), then wait 6 minutes (> 5-min RateLimitWindowSeconds) and run cleanup job.
        var login1 = await Run<IMfaLoginChallengeService, LoginResponseData>(s => s.EvaluatePostPasswordLoginAsync(user), Register);
        for (var i = 0; i < 2; i++)
        {
            await Should.ThrowAsync<MfaVerificationFailedException>(() => Run<IMfaLoginChallengeService, LoginResponseData>(s =>
                s.VerifyLoginChallengeAsync(new VerifyMfaChallengeCommand
                {
                    ChallengeToken = login1.ChallengeToken,
                    Code = ComputeWrongTotp(secret)
                }), Register));
        }

        Clock.Advance(TimeSpan.FromMinutes(6));
        await Run<IMfaRateLimiter>(l => l.PurgeExpiredAsync(), Register);

        // Attempt 3 in the next window MUST still hit cumulative threshold -> locked + audit event emitted.
        var login2 = await Run<IMfaLoginChallengeService, LoginResponseData>(s => s.EvaluatePostPasswordLoginAsync(user), Register);
        await Should.ThrowAsync<MfaVerificationFailedException>(() => Run<IMfaLoginChallengeService, LoginResponseData>(s =>
            s.VerifyLoginChallengeAsync(new VerifyMfaChallengeCommand
            {
                ChallengeToken = login2.ChallengeToken,
                Code = ComputeWrongTotp(secret)
            }), Register));

        var blocked = await Should.ThrowAsync<MfaRateLimitedException>(() => Run<IMfaLoginChallengeService, LoginResponseData>(s =>
            s.EvaluatePostPasswordLoginAsync(user), Register));
        blocked.RetryAfterSeconds.ShouldBeInRange(55, 60);

        var auditCount = await Run<IRepository, int>(r => r.CountAsync<Event>(
            e => e.DocumentId == userId && e.Category == EventCategory.UserTwoFactorRateLimited));
        auditCount.ShouldBe(1);

        // After 24h+ of inactivity, PurgeExpiredAsync clears the decayed account row and the next failure starts fresh.
        Clock.Advance(TimeSpan.FromSeconds(TwoFactorAuthenticationSetting.RateLimitBackoffDecaySeconds + 120));
        await Run<IMfaRateLimiter>(l => l.PurgeExpiredAsync(), Register);

        var login3 = await Run<IMfaLoginChallengeService, LoginResponseData>(s => s.EvaluatePostPasswordLoginAsync(user), Register);
        await Should.ThrowAsync<MfaVerificationFailedException>(() => Run<IMfaLoginChallengeService, LoginResponseData>(s =>
            s.VerifyLoginChallengeAsync(new VerifyMfaChallengeCommand
            {
                ChallengeToken = login3.ChallengeToken,
                Code = ComputeWrongTotp(secret)
            }), Register));

        // Only 1 failure since decay -> must still be allowed.
        var stillAllowed = await Run<IMfaLoginChallengeService, LoginResponseData>(s => s.EvaluatePostPasswordLoginAsync(user), Register);
        stillAllowed.Stage.ShouldBe(LoginStages.MfaRequired);
    }

    [Fact]
    public async Task PolicyUpdate_WithExpectedPolicyVersion_PreventsSilentOverwriteAcrossConcurrentAdmins()
    {
        await ResetGlobalSettingsAsync();
        await Run<IRepository>(r => r.ExecuteDeleteAsync<UserTwoFactorPolicy>(_ => true));

        var adminA = await AddUserAsync("policy-admin-a");
        var adminB = await AddUserAsync("policy-admin-b");
        var alice = await AddUserAsync("policy-alice");
        var bob = await AddUserAsync("policy-bob");
        var secretA = await EnrollSelfAsync(adminA);
        var secretB = await EnrollSelfAsync(adminB);

        var loadedA = await Run<IAuthenticationSettingsService, AuthenticationSettingsDto>(s => s.GetAsync(adminA));
        var loadedB = await Run<IAuthenticationSettingsService, AuthenticationSettingsDto>(s => s.GetAsync(adminB));
        loadedA.TwoFactorPolicyVersion.ShouldBe(0);
        loadedB.TwoFactorPolicyVersion.ShouldBe(0);

        // Admin A saves first with ExpectedPolicyVersion = 0 -> succeeds (version becomes 1).
        Clock.Advance(TimeSpan.FromSeconds(35));
        var savedA = await Run<IAuthenticationSettingsService, AuthenticationSettingsDto>(s => s.UpdateAsync(adminA, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = false,
            IncludedUserIds = [alice],
            ExpectedPolicyVersion = loadedA.TwoFactorPolicyVersion,
            OperatorVerificationCode = ComputeTotp(secretA)
        }));
        savedA.TwoFactorPolicyVersion.ShouldBe(1);
        savedA.IncludedUserIds.ShouldBe([alice]);

        // Admin B saves stale snapshot with ExpectedPolicyVersion = 0 -> 409 conflict without clobbering Alice or burning B's TOTP!
        var codeB = ComputeTotp(secretB);
        await Should.ThrowAsync<AuthenticationSettingsConcurrentChangeException>(() =>
            Run<IAuthenticationSettingsService, AuthenticationSettingsDto>(s => s.UpdateAsync(adminB, new UpdateAuthenticationSettingsCommand
            {
                RequireTwoFactor = false,
                IncludedUserIds = [bob],
                ExpectedPolicyVersion = loadedB.TwoFactorPolicyVersion,
                OperatorVerificationCode = codeB
            })));

        // Admin B reloads (sees Alice at version 1) and retries with the SAME TOTP code -> succeeds!
        var reloadedB = await Run<IAuthenticationSettingsService, AuthenticationSettingsDto>(s => s.GetAsync(adminB));
        reloadedB.TwoFactorPolicyVersion.ShouldBe(1);
        reloadedB.IncludedUserIds.ShouldBe([alice]);

        var savedB = await Run<IAuthenticationSettingsService, AuthenticationSettingsDto>(s => s.UpdateAsync(adminB, new UpdateAuthenticationSettingsCommand
        {
            RequireTwoFactor = false,
            IncludedUserIds = [alice, bob],
            ExpectedPolicyVersion = reloadedB.TwoFactorPolicyVersion,
            OperatorVerificationCode = codeB
        }));
        savedB.TwoFactorPolicyVersion.ShouldBe(2);
        savedB.IncludedUserIds.ShouldBe([alice, bob]);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private async Task<NpgsqlConnection> OpenConnectionAsync()
    {
        var connectionString = await Run<SquidDbContext, string>(db => Task.FromResult(db.Database.GetConnectionString()));
        var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        return connection;
    }

    private static async Task WaitForBlockedQueriesAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, string pattern, int expected = 1)
    {
        // PostgreSQL row lock waiters normally wait on a transaction ID, not on the table itself.
        await using var probe = new NpgsqlCommand("""
            SELECT count(*) FROM pg_stat_activity
            WHERE datname = current_database() AND query ILIKE @pattern
              AND pg_backend_pid() = ANY(pg_blocking_pids(pid))
            """, connection, transaction);
        probe.Parameters.AddWithValue("pattern", pattern);
        await using var refresh = new NpgsqlCommand("SELECT pg_stat_clear_snapshot()", connection, transaction);
        for (var attempt = 0; attempt < 200; attempt++)
        {
            await refresh.ExecuteNonQueryAsync();
            if (Convert.ToInt32(await probe.ExecuteScalarAsync()) == expected)
                return;

            await Task.Delay(50);
        }

        throw new TimeoutException($"Expected {expected} blocked queries matching {pattern}.");
    }

    private async Task ResetGlobalSettingsAsync()
    {
        await Run<IRepository>(r => r.ExecuteDeleteAsync<AuthenticationSettings>(_ => true));
    }

    private const string DefaultTestPassword = "IntegrationTestPassword123!";

    [Fact]
    public async Task StartSelfEnrollment_WrongCurrentPassword_RejectsWithoutCreatingPendingRow()
    {
        var userId = await AddUserAsync("self-enroll-pwd-guard", plainPassword: "RealPassword123!");

        await Should.ThrowAsync<UnauthorizedAccessException>(() => Run<IMfaEnrollmentService, MfaEnrollmentSetupDto>(s =>
            s.StartSelfEnrollmentAsync(userId, new StartSelfMfaEnrollmentCommand
            {
                CurrentPassword = "WrongPassword123!",
                FactorType = MfaFactorTypes.Totp
            })));

        var hasPending = await Run<IRepository, bool>(r => r.AnyAsync<UserAccountMfa>(m => m.UserAccountId == userId));
        hasPending.ShouldBeFalse();
    }

    private async Task<int> AddUserAsync(string prefix, string plainPassword = null)
    {
        var user = new UserAccount
        {
            UserName = $"{prefix}-{Guid.NewGuid():N}",
            NormalizedUserName = string.Empty,
            DisplayName = prefix,
            PasswordHash = string.Empty,
            CreatedDate = Clock.GetUtcNow(),
            LastModifiedDate = Clock.GetUtcNow()
        };
        user.NormalizedUserName = user.UserName.ToUpperInvariant();
        user.PasswordHash = new PasswordHasher<UserAccount>().HashPassword(user, plainPassword ?? DefaultTestPassword);

        await Run<IRepository, IUnitOfWork>(async (repo, uow) =>
        {
            await repo.InsertAsync(user);
            await uow.SaveChangesAsync();
        });

        return user.Id;
    }

    private async Task<string> EnrollSelfAsync(int userId, string plainPassword = null)
    {
        var setup = await Run<IMfaEnrollmentService, MfaEnrollmentSetupDto>(s =>
            s.StartSelfEnrollmentAsync(userId, new StartSelfMfaEnrollmentCommand
            {
                CurrentPassword = plainPassword ?? DefaultTestPassword,
                FactorType = MfaFactorTypes.Totp
            }));
        await Run<IMfaEnrollmentService, MfaEnrollmentConfirmData>(s =>
            s.ConfirmSelfEnrollmentAsync(userId, new ConfirmSelfMfaEnrollmentCommand
            {
                Code = ComputeTotp(setup.ManualEntryKey)
            }));

        return setup.ManualEntryKey;
    }

    private async Task GrantPermissionAsync(int userId, params Permission[] permissions)
    {
        await Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>(async (teams, roles, scopedRoles) =>
        {
            var roleName = $"role-{Guid.NewGuid():N}";
            var role = new UserRole { Name = roleName, Description = roleName, IsBuiltIn = false };
            await roles.AddAsync(role);
            await roles.SetPermissionsAsync(role.Id, permissions.Select(p => p.ToString()).ToList());

            var team = new Team { Name = $"team-{Guid.NewGuid():N}", SpaceId = 1 };
            await teams.AddAsync(team);
            await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = userId });
            await scopedRoles.AddAsync(new ScopedUserRole { TeamId = team.Id, UserRoleId = role.Id, SpaceId = null });
        });
    }

    private string ComputeTotp(string base32Secret, int stepOffset = 0)
    {
        TotpFactorProvider.TryBase32Decode(base32Secret, out var secretBytes).ShouldBeTrue();
        var step = TotpFactorProvider.GetTimestep(Clock.GetUtcNow()) + stepOffset;
        return TotpFactorProvider.ComputeCode(secretBytes, step);
    }

    private string ComputeWrongTotp(string base32Secret)
    {
        var valid = new HashSet<string>(StringComparer.Ordinal)
        {
            ComputeTotp(base32Secret, -1),
            ComputeTotp(base32Secret, 0),
            ComputeTotp(base32Secret, 1)
        };

        foreach (var candidate in new[] { "000000", "111111", "222222", "333333" })
        {
            if (!valid.Contains(candidate))
                return candidate;
        }

        return "999999";
    }

    private sealed class TestClock(DateTimeOffset startUtc) : TimeProvider
    {
        private long _utcTicks = startUtc.UtcTicks;

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

        public void Advance(TimeSpan delta) => Interlocked.Add(ref _utcTicks, delta.Ticks);
    }

    private sealed class FixedIpResolver(string ip) : IMfaClientIpResolver
    {
        public string ResolveClientIp() => ip;
    }

    private sealed class FailingEventService(Exception failure) : IEventService
    {
        public Task RecordAsync(RecordEventRequest request, CancellationToken cancellationToken = default) => Task.FromException(failure);
        public Task<Squid.Message.Requests.Events.GetEventsResponseData> GetEventsAsync(Squid.Message.Requests.Events.GetEventsRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<Squid.Message.Response.PagedResult<Squid.Message.Requests.Events.EventDto>> ListEventsAsync(Squid.Message.Requests.Events.ListEventsRequest request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<int> PruneByServerTaskIdsAsync(IReadOnlyCollection<int> serverTaskIds, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }
}
