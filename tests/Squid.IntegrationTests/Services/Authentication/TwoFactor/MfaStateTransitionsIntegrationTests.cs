using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.Authentication.TwoFactor;
using Squid.Core.Settings.Authentication;
using Squid.Message.Commands.Account;
using Squid.Message.Constants;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Account;
using Squid.Message.Requests.Account;

namespace Squid.IntegrationTests.Services.Authentication.TwoFactor;

/// <summary>
/// MFA state transitions against real PostgreSQL and separate scoped DbContexts.
/// </summary>
public sealed class MfaStateTransitionsIntegrationTests : IntegrationTestBase<MfaStateTransitionsIntegrationTests>
{
    public MfaStateTransitionsIntegrationTests()
        : base("MfaStateTransitions", "squid_it_mfa_state_transitions", RegisterFakes)
    {
    }

    [Fact]
    public async Task EnrollmentAndRecoveryCodeUse_PersistEveryStateTransitionAcrossContexts()
    {
        var userId = await AddUserAsync();

        var setup = await Run<IMfaEnrollmentService, MfaEnrollmentSetupDto>(service =>
            service.StartSelfEnrollmentAsync(userId, new StartSelfMfaEnrollmentCommand
            {
                CurrentPassword = TestPassword,
                FactorType = MfaFactorTypes.Totp
            }));
        var enrollment = await Run<IMfaEnrollmentService, MfaEnrollmentConfirmData>(service =>
            service.ConfirmSelfEnrollmentAsync(userId, new ConfirmSelfMfaEnrollmentCommand
            {
                Code = ComputeTotp(setup.ManualEntryKey)
            }));

        enrollment.Stage.ShouldBe(LoginStages.Authenticated);
        enrollment.RecoveryCodes.Count.ShouldBe(TwoFactorAuthenticationSetting.DefaultRecoveryCodeCount);

        var enabledMfa = await ReadMfaAsync(userId);
        enabledMfa.EnabledAt.ShouldNotBeNull();
        enabledMfa.PendingSecretCiphertext.ShouldBeNull();
        (await ReadSignInVersionAsync(userId)).ShouldBe(1);
        (await CountUnusedRecoveryCodesAsync(userId)).ShouldBe(enrollment.RecoveryCodes.Count);
        (await CountEventsAsync(userId, EventCategory.UserTwoFactorEnrolled)).ShouldBe(1);

        var user = await ReadUserAsync(userId);
        var login = await Run<IMfaLoginChallengeService, LoginResponseData>(service =>
            service.EvaluatePostPasswordLoginAsync(user));
        login.Stage.ShouldBe(LoginStages.MfaRequired);
        login.FactorType.ShouldBe(MfaFactorTypes.Totp);

        var recovery = await Run<IMfaLoginChallengeService, LoginResponseData>(service =>
            service.VerifyLoginChallengeAsync(new VerifyMfaChallengeCommand
            {
                ChallengeToken = login.ChallengeToken,
                RecoveryCode = enrollment.RecoveryCodes[0]
            }));

        recovery.Stage.ShouldBe(LoginStages.EnrollmentRequired);
        recovery.AccessToken.ShouldBeNull();
        recovery.ChallengeToken.ShouldNotBeNullOrWhiteSpace();

        var disabledMfa = await ReadMfaAsync(userId);
        disabledMfa.EnabledAt.ShouldBeNull();
        disabledMfa.SecretCiphertext.ShouldBeNull();
        disabledMfa.PendingSecretCiphertext.ShouldBeNull();
        disabledMfa.ReenrollmentRequired.ShouldBeTrue();
        (await ReadSignInVersionAsync(userId)).ShouldBe(2);
        (await CountUnusedRecoveryCodesAsync(userId)).ShouldBe(0);
        (await CountEventsAsync(userId, EventCategory.UserRecoveryCodeUsed)).ShouldBe(1);

        // Re-logging in after recovery-code use must STILL require re-enrollment even when global policy is OFF.
        var reLoginAfterRecovery = await Run<IMfaLoginChallengeService, LoginResponseData>(service =>
            service.EvaluatePostPasswordLoginAsync(user));
        reLoginAfterRecovery.Stage.ShouldBe(LoginStages.EnrollmentRequired);
        reLoginAfterRecovery.AccessToken.ShouldBeNull();

        var oldChallenge = await Run<IRepository, MfaAuthChallenge>(repository => repository
            .QueryNoTracking<MfaAuthChallenge>(c => c.UserAccountId == userId
                && c.Purpose == MfaChallengePurposes.LoginVerify
                && c.ConsumedAt != null)
            .SingleAsync());
        oldChallenge.ConsumedAt.ShouldNotBeNull();

        var reEnrollment = await Run<IRepository, MfaAuthChallenge>(repository => repository
            .QueryNoTracking<MfaAuthChallenge>(c => c.UserAccountId == userId
                && c.Purpose == MfaChallengePurposes.Enrollment
                && c.ConsumedAt == null)
            .SingleAsync());
        reEnrollment.ExpiresAt.ShouldBeGreaterThan(DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task ConcurrentChallengeIssuance_LeavesOnlyOneActiveChallengePerPurpose()
    {
        var userId = await AddUserAsync();
        Task<IssuedMfaChallenge> IssueAsync(string purpose) =>
            Run<IMfaChallengeStore, IssuedMfaChallenge>(store => store.CreateAsync(userId, purpose));

        var other = await IssueAsync(MfaChallengePurposes.Enrollment);
        var issued = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => IssueAsync(MfaChallengePurposes.LoginVerify)));
        var active = await Run<IRepository, List<Guid>>(r => r.QueryNoTracking<MfaAuthChallenge>(
            c => c.UserAccountId == userId && c.ConsumedAt == null).Select(c => c.Id).ToListAsync());

        active.Count.ShouldBe(2);
        active.ShouldContain(other.ChallengeId);
        issued.Count(c => active.Contains(c.ChallengeId)).ShouldBe(1);
    }

    [Fact]
    public async Task ChallengeAndRecoveryCodeConsumption_IsSingleUseAcrossIndependentContexts()
    {
        var userId = await AddUserAsync();
        var challengeStoreResult = await Run<IMfaChallengeStore, IssuedMfaChallenge>(store =>
            store.CreateAsync(userId, MfaChallengePurposes.LoginVerify));

        var challengeConsumes = await Task.WhenAll(
            ConsumeChallengeAsync(challengeStoreResult.ChallengeId),
            ConsumeChallengeAsync(challengeStoreResult.ChallengeId));

        challengeConsumes.Count(consumed => consumed).ShouldBe(1);
        var challenge = await ReadChallengeAsync(challengeStoreResult.ChallengeId);
        challenge.ConsumedAt.ShouldNotBeNull();

        var recoveryCodes = await Run<IMfaRecoveryCodeStore, List<string>>(store => store.GenerateAndReplaceAsync(userId));
        var recoveryConsumes = await Task.WhenAll(
            ConsumeRecoveryCodeAsync(userId, recoveryCodes[0]),
            ConsumeRecoveryCodeAsync(userId, recoveryCodes[0]));

        recoveryConsumes.Count(consumed => consumed).ShouldBe(1);
        (await CountUnusedRecoveryCodesAsync(userId)).ShouldBe(recoveryCodes.Count - 1);
    }

    private Task<bool> ConsumeChallengeAsync(Guid challengeId) => Run<IMfaChallengeStore, bool>(store =>
        store.TryConsumeAsync(challengeId, MfaChallengePurposes.LoginVerify));

    private Task<bool> ConsumeRecoveryCodeAsync(int userId, string recoveryCode) => Run<IMfaRecoveryCodeStore, bool>(store =>
        store.TryConsumeAsync(userId, recoveryCode));

    private const string TestPassword = "IntegrationPassword123!";

    private async Task<int> AddUserAsync()
    {
        var user = new UserAccount
        {
            UserName = $"mfa-{Guid.NewGuid():N}",
            NormalizedUserName = string.Empty,
            DisplayName = "MFA integration user",
            PasswordHash = string.Empty,
            CreatedDate = DateTimeOffset.UtcNow,
            LastModifiedDate = DateTimeOffset.UtcNow
        };

        user.NormalizedUserName = user.UserName.ToUpperInvariant();
        user.PasswordHash = new PasswordHasher<UserAccount>().HashPassword(user, TestPassword);
        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(user);
            await unitOfWork.SaveChangesAsync();
        });

        return user.Id;
    }

    private Task<UserAccountMfa> ReadMfaAsync(int userId) => Run<IRepository, UserAccountMfa>(repository => repository
        .QueryNoTracking<UserAccountMfa>(m => m.UserAccountId == userId)
        .SingleAsync());

    private Task<int> ReadSignInVersionAsync(int userId) => Run<IRepository, int>(repository => repository
        .QueryNoTracking<UserAccount>(user => user.Id == userId)
        .Select(user => user.SignInVersion)
        .SingleAsync());

    private Task<int> CountUnusedRecoveryCodesAsync(int userId) => Run<IRepository, int>(repository => repository
        .CountAsync<MfaRecoveryCode>(code => code.UserAccountId == userId && code.UsedAt == null));

    private Task<int> CountEventsAsync(int userId, EventCategory category) => Run<IRepository, int>(repository => repository
        .CountAsync<Event>(eventRow => eventRow.UserId == userId
            && eventRow.DocumentId == userId
            && eventRow.Category == category));

    private Task<MfaAuthChallenge> ReadChallengeAsync(Guid challengeId) => Run<IRepository, MfaAuthChallenge>(repository => repository
        .QueryNoTracking<MfaAuthChallenge>(challenge => challenge.Id == challengeId)
        .SingleAsync());

    private Task<UserAccount> ReadUserAsync(int userId) => Run<IRepository, UserAccount>(repository => repository
        .QueryNoTracking<UserAccount>(user => user.Id == userId)
        .SingleAsync());

    private static string ComputeTotp(string base32Secret)
    {
        var secret = DecodeBase32(base32Secret);
        var timestep = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / TotpFactorProvider.PeriodSeconds;
        Span<byte> counter = stackalloc byte[sizeof(long)];
        BinaryPrimitives.WriteInt64BigEndian(counter, timestep);

        using var hmac = new HMACSHA1(secret);
        var hash = hmac.ComputeHash(counter.ToArray());
        var offset = hash[^1] & 0x0F;
        var binaryCode = ((hash[offset] & 0x7F) << 24)
            | ((hash[offset + 1] & 0xFF) << 16)
            | ((hash[offset + 2] & 0xFF) << 8)
            | (hash[offset + 3] & 0xFF);

        return (binaryCode % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
    }

    private static byte[] DecodeBase32(string value)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var buffer = 0;
        var bits = 0;
        var bytes = new List<byte>();

        foreach (var character in value.TrimEnd('=').ToUpperInvariant())
        {
            var index = alphabet.IndexOf(character);
            index.ShouldBeGreaterThanOrEqualTo(0);
            buffer = (buffer << 5) | index;
            bits += 5;

            if (bits < 8) continue;

            bits -= 8;
            bytes.Add((byte)(buffer >> bits));
            buffer &= (1 << bits) - 1;
        }

        return bytes.ToArray();
    }

    private static void RegisterFakes(ContainerBuilder builder)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string>
            {
                ["Authentication:Jwt:SymmetricKey"] = "squid-integration-mfa-state-transitions-key"
            })
            .Build();

        builder.RegisterInstance(new UserTokenService(configuration)).As<IUserTokenService>();
        builder.RegisterInstance(new MfaRateLimitKeyProvider(configuration)).As<IMfaRateLimitKeyProvider>().SingleInstance();
    }
}
