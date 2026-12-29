using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Autofac;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Account;
using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.Authentication.TwoFactor;
using Squid.Core.Services.Authentication.TwoFactor.Exceptions;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.Events;
using Squid.Core.Services.Teams;
using Squid.Core.Settings.Authentication;
using Squid.E2ETests.Infrastructure;
using Squid.Message.Commands.Account;
using Squid.Message.Commands.Authentication;
using Squid.Message.Constants;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Account;
using Squid.Message.Models.Events;
using Squid.Message.Requests.Account;
using Xunit;

namespace Squid.E2ETests.Authentication;

/// <summary>
/// High-fidelity end-to-end verification of generic two-factor authentication (TOTP + recovery codes)
/// and instance-wide forced 2FA enforcement over the real API host, TestServer HTTP pipeline,
/// real isolated Postgres database, and real Redis cache.
/// </summary>
[Trait("Category", "E2E")]
public class TwoFactorAuthenticationE2ETests : IClassFixture<TwoFactorApiHostE2EFixture>, IAsyncLifetime
{
    private const int SpaceId = 1;
    private const string Password = "Password123!";
    private const string ApiKeyHeader = "X-API-KEY";

    private readonly TwoFactorApiHostE2EFixture _fixture;

    private TestCaller _admin;
    private TestCaller _alice;
    private TestCaller _bob;

    public TwoFactorAuthenticationE2ETests(TwoFactorApiHostE2EFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        await _fixture.Run<IRepository>(async repository =>
        {
            await repository.ExecuteDeleteAsync<AuthenticationSettings>(_ => true).ConfigureAwait(false);
            await repository.ExecuteDeleteAsync<MfaRateLimit>(_ => true).ConfigureAwait(false);
        });

        _admin = await CreateAdministratorAsync();
        _alice = await CreatePersonAsync("alice");
        _bob = await CreatePersonAsync("bob");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task PolicyUpdate_MissingOrNullSwitch_LeavesEnforcementAuditAndVerificationCodeIntact()
    {
        const string path = "/api/v2/authentication-settings";
        Task<int> CountPolicyChangesAsync() => _fixture.Run<IRepository, int>(repository =>
            repository.CountAsync<Event>(e => e.Category == EventCategory.TwoFactorPolicyChanged && e.UserId == _admin.Id));

        var (secret, jwt) = await EnrollAdminAndEnableGlobalTwoFactorAsync();
        var before = await _fixture.Run<IAuthenticationSettingsService, AuthenticationSettingsDto>(s => s.GetAsync(_admin.Id));
        before.RequireTwoFactor.ShouldBeTrue();
        var changes = await CountPolicyChangesAsync();
        AdvanceTimestep();
        var operatorVerificationCode = ComputeTotp(secret);

        var missing = await SendJwtAsync(jwt, HttpMethod.Put, path, new { operatorVerificationCode });
        missing.Status.ShouldBe(HttpStatusCode.BadRequest, missing.Raw);
        var explicitNull = await SendJwtAsync(jwt, HttpMethod.Put, path, new { requireTwoFactor = (bool?)null, operatorVerificationCode });
        explicitNull.Status.ShouldBe(HttpStatusCode.BadRequest, explicitNull.Raw);

        var after = await _fixture.Run<IAuthenticationSettingsService, AuthenticationSettingsDto>(s => s.GetAsync(_admin.Id));
        after.RequireTwoFactor.ShouldBeTrue();
        after.TwoFactorPolicyVersion.ShouldBe(before.TwoFactorPolicyVersion);
        after.TwoFactorEnforcedAt.ShouldBe(before.TwoFactorEnforcedAt);
        (await CountPolicyChangesAsync()).ShouldBe(changes);

        var disable = await SendJwtAsync(jwt, HttpMethod.Put, path, new { requireTwoFactor = false, operatorVerificationCode });
        disable.Status.ShouldBe(HttpStatusCode.OK, disable.Raw);
        disable.Data["requireTwoFactor"]!.GetValue<bool>().ShouldBeFalse();
        (await CountPolicyChangesAsync()).ShouldBe(changes + 1);
    }

    [Fact]
    public async Task RecoveryAudit_RecordsChallengeOwnerWithoutTheAmbientApiKey()
    {
        var (_, adminJwt) = await EnrollAdminAndEnableGlobalTwoFactorAsync();
        var adminKey = await CreateMyApiKeyAsync(adminJwt, "audit provenance");
        var enrollment = await LoginHttpAsync(_alice.UserName, Password);
        var (_, _, codes) = await CompleteChallengeEnrollmentAsync(enrollment.Data["challengeToken"]!.GetValue<string>());
        var login = await LoginHttpAsync(_alice.UserName, Password);

        var recovery = await SendCoreAsync(request =>
        {
            request.Headers.Add(ApiKeyHeader, adminKey);
            request.Headers.UserAgent.ParseAdd("test-browser/1.0");
        }, HttpMethod.Post, "/api/v2/mfa-challenges/verify", new
        {
            challengeToken = login.Data["challengeToken"]!.GetValue<string>(),
            recoveryCode = codes[0]
        });

        recovery.Status.ShouldBe(HttpStatusCode.OK, recovery.Raw);
        var recorded = await _fixture.Run<IRepository, Event>(repo => repo.QueryNoTracking<Event>(
            e => e.DocumentId == _alice.Id && e.Category == EventCategory.UserRecoveryCodeUsed).SingleAsync());
        recorded.UserId.ShouldBe(_alice.Id);
        recorded.Username.ShouldBe(_alice.UserName);
        recorded.EstablishedWith.ShouldBe(EventIdentityEstablishedWith.SignInChallenge);
        recorded.ApiKeyId.ShouldBeNull();
        recorded.Origin.ShouldBe(CallerOrigin.None);
        recorded.UserAgent.ShouldBe("test-browser/1.0");
    }

    [Fact]
    public async Task PolicyUpdate_AuditWriteFails_LeavesPolicyUnchanged()
    {
        Task<AuthenticationSettingsDto> ReadPolicyAsync() =>
            _fixture.Run<IAuthenticationSettingsService, AuthenticationSettingsDto>(service => service.GetAsync(_admin.Id));

        var (secret, _) = await EnrollAdminAndEnableGlobalTwoFactorAsync();
        var before = await ReadPolicyAsync();
        before.RequireTwoFactor.ShouldBeTrue();
        AdvanceTimestep();

        var events = Substitute.For<IEventService>();
        var failure = new IOException("Audit write failed");
        events.RecordAsync(Arg.Any<RecordEventRequest>(), Arg.Any<CancellationToken>()).Returns(Task.FromException(failure));
        var command = new UpdateAuthenticationSettingsCommand { RequireTwoFactor = false, OperatorVerificationCode = ComputeTotp(secret) };

        var error = await Should.ThrowAsync<IOException>(() =>
            _fixture.Run<IAuthenticationSettingsService, AuthenticationSettingsDto>(
                service => service.UpdateAsync(_admin.Id, command),
                builder => builder.RegisterInstance(events).As<IEventService>()));

        error.ShouldBeSameAs(failure);
        var after = await ReadPolicyAsync();
        after.RequireTwoFactor.ShouldBe(before.RequireTwoFactor);
        after.TwoFactorPolicyVersion.ShouldBe(before.TwoFactorPolicyVersion);
        after.TwoFactorEnforcedAt.ShouldBe(before.TwoFactorEnforcedAt);
    }

    public enum AccountChange { SelfPasswordChange, AdminPasswordReset, Disable }

    [Theory]
    [InlineData(AccountChange.SelfPasswordChange)]
    [InlineData(AccountChange.AdminPasswordReset)]
    [InlineData(AccountChange.Disable)]
    public async Task AccountChange_ChallengeRevocationFails_RollsBackAccount(AccountChange change)
    {
        Task<UserAccount> ReadAccountAsync() => _fixture.Run<IRepository, UserAccount>(
            repository => repository.FirstOrDefaultAsync<UserAccount>(user => user.Id == _bob.Id));

        var before = await ReadAccountAsync();
        var store = Substitute.For<IMfaChallengeStore>();
        var failure = new IOException("Challenge revocation failed");
        store.RevokeUserChallengesAsync(_bob.Id, Arg.Any<CancellationToken>()).Returns(Task.FromException(failure));

        await using var scope = _fixture.LifetimeScope.BeginLifetimeScope(builder => builder.RegisterInstance(store).As<IMfaChallengeStore>());
        var accounts = scope.Resolve<IAccountService>();
        var error = await Should.ThrowAsync<IOException>(() => change switch
        {
            AccountChange.SelfPasswordChange => accounts.ChangePasswordAsync(_bob.Id, Password, "Updated-Password-123!", isSelf: true),
            AccountChange.AdminPasswordReset => accounts.ChangePasswordAsync(_bob.Id, null, "Reset-Password-123!", isSelf: false),
            AccountChange.Disable => accounts.UpdateUserStatusAsync(_bob.Id, isDisabled: true, currentUserId: _admin.Id),
            _ => throw new ArgumentOutOfRangeException(nameof(change))
        });

        error.ShouldBeSameAs(failure);
        var after = await ReadAccountAsync();
        after.SignInVersion.ShouldBe(before.SignInVersion);
        after.IsDisabled.ShouldBe(before.IsDisabled);
        after.MustChangePassword.ShouldBe(before.MustChangePassword);
        string.Equals(after.PasswordHash, before.PasswordHash, StringComparison.Ordinal).ShouldBeTrue();
    }

    [Fact]
    public async Task SelfPasswordChange_WhenMfaIsRequired_RevokesPendingChallengeAndReturnsUsableSignIn()
    {
        var (_, adminJwt) = await EnrollAdminAndEnableGlobalTwoFactorAsync();
        var pending = await _fixture.Run<IMfaChallengeStore, IssuedMfaChallenge>(
            store => store.CreateAsync(_admin.Id, MfaChallengePurposes.LoginVerify));

        var change = await SendJwtAsync(adminJwt, HttpMethod.Post, $"/api/v2/users/{_admin.Id}/password", new
        {
            currentPassword = Password,
            newPassword = "Updated-Password-123!"
        });
        change.Status.ShouldBe(HttpStatusCode.OK, change.Raw);

        var revoked = await _fixture.Run<IRepository, bool>(repository => repository.AnyAsync<MfaAuthChallenge>(
            challenge => challenge.Id == pending.ChallengeId && challenge.ConsumedAt != null));
        revoked.ShouldBeTrue();
        var me = await SendJwtAsync(change.Data["accessToken"]!.GetValue<string>(), HttpMethod.Get, "/api/v2/users/me");
        me.Status.ShouldBe(HttpStatusCode.OK, me.Raw);
    }

    [Fact]
    public async Task SelfEnrollment_RateLimitResetFails_LeavesFactorAndRecoveryCodesUnchanged()
    {
        var setup = await _fixture.Run<IMfaEnrollmentService, MfaEnrollmentSetupDto>(service =>
            service.StartSelfEnrollmentAsync(_alice.Id, new StartSelfMfaEnrollmentCommand { CurrentPassword = Password }));
        var command = new ConfirmSelfMfaEnrollmentCommand { Code = ComputeTotp(setup.ManualEntryKey) };
        var failure = new IOException("Account rate limit reset failed");

        var error = await Should.ThrowAsync<IOException>(() =>
            _fixture.Run<IMfaEnrollmentService, MfaEnrollmentConfirmData>(
                service => service.ConfirmSelfEnrollmentAsync(_alice.Id, command),
                builder => FailRateLimitReset(builder, failure)));

        error.ShouldBeSameAs(failure);
        var status = await SendJwtAsync(_alice.Jwt, HttpMethod.Get, "/api/v2/users/me/mfa");
        status.Status.ShouldBe(HttpStatusCode.OK, status.Raw);
        status.Data["enabled"]!.GetValue<bool>().ShouldBeFalse();
        status.Data["unusedRecoveryCodeCount"]!.GetValue<int>().ShouldBe(0);
        (await _fixture.Run<IRepository, bool>(repository => repository.AnyAsync<Event>(
            e => e.DocumentId == _alice.Id && e.Category == EventCategory.UserTwoFactorEnrolled))).ShouldBeFalse();
    }

    [Fact]
    public async Task ChallengeEnrollment_TokenGenerationFails_CanRetryWithSameChallenge()
    {
        await EnrollAdminAndEnableGlobalTwoFactorAsync();
        var login = await LoginHttpAsync(_alice.UserName, Password);
        login.Status.ShouldBe(HttpStatusCode.OK, login.Raw);
        var challengeToken = login.Data["challengeToken"]!.GetValue<string>();
        var setup = await SendAnonymousAsync(HttpMethod.Post, "/api/v2/mfa-challenges/enrollment/start", new { challengeToken });
        setup.Status.ShouldBe(HttpStatusCode.OK, setup.Raw);
        var command = new ConfirmMfaEnrollmentCommand
        {
            ChallengeToken = challengeToken,
            Code = ComputeTotp(setup.Data["manualEntryKey"]!.GetValue<string>())
        };
        var tokens = Substitute.For<IUserTokenService>();
        var failure = new InvalidOperationException("Token generation failed");
        tokens.GenerateMfaToken(Arg.Any<UserAccount>(), Arg.Any<VerifiedMfaSession>()).Returns(_ => throw failure);

        var error = await Should.ThrowAsync<InvalidOperationException>(() =>
            _fixture.Run<IMfaEnrollmentService, MfaEnrollmentConfirmData>(
                service => service.ConfirmEnrollmentAsync(command),
                builder => builder.RegisterInstance(tokens).As<IUserTokenService>()));

        error.ShouldBeSameAs(failure);
        var retry = await SendAnonymousAsync(HttpMethod.Post, "/api/v2/mfa-challenges/enrollment/confirm", command);
        retry.Status.ShouldBe(HttpStatusCode.OK, retry.Raw);
        retry.Data["stage"]!.GetValue<string>().ShouldBe(LoginStages.Authenticated);
        retry.Data["accessToken"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();
        ReadStringList(retry.Data["recoveryCodes"]).Count.ShouldBe(TwoFactorAuthenticationSetting.DefaultRecoveryCodeCount);
    }

    [Fact]
    public async Task RecoveryCode_RateLimitResetFails_PreservesFactorCodesAndLoginChallenge()
    {
        await EnrollAdminAndEnableGlobalTwoFactorAsync();
        var enrollment = await LoginHttpAsync(_alice.UserName, Password);
        enrollment.Status.ShouldBe(HttpStatusCode.OK, enrollment.Raw);
        var (_, jwt, codes) = await CompleteChallengeEnrollmentAsync(enrollment.Data["challengeToken"]!.GetValue<string>());
        var login = await LoginHttpAsync(_alice.UserName, Password);
        login.Status.ShouldBe(HttpStatusCode.OK, login.Raw);
        var command = new VerifyMfaChallengeCommand
        {
            ChallengeToken = login.Data["challengeToken"]!.GetValue<string>(),
            RecoveryCode = codes[0]
        };
        var failure = new IOException("Account rate limit reset failed");

        var error = await Should.ThrowAsync<IOException>(() =>
            _fixture.Run<IMfaLoginChallengeService, LoginResponseData>(
                service => service.VerifyLoginChallengeAsync(command),
                builder => FailRateLimitReset(builder, failure)));

        error.ShouldBeSameAs(failure);
        var status = await SendJwtAsync(jwt, HttpMethod.Get, "/api/v2/users/me/mfa");
        status.Status.ShouldBe(HttpStatusCode.OK, status.Raw);
        status.Data["enabled"]!.GetValue<bool>().ShouldBeTrue();
        status.Data["unusedRecoveryCodeCount"]!.GetValue<int>().ShouldBe(codes.Count);
        (await _fixture.Run<IRepository, bool>(repository => repository.AnyAsync<MfaAuthChallenge>(
            c => c.UserAccountId == _alice.Id && c.Purpose == MfaChallengePurposes.Enrollment && c.ConsumedAt == null))).ShouldBeFalse();

        var retry = await SendAnonymousAsync(HttpMethod.Post, "/api/v2/mfa-challenges/verify", command);
        retry.Status.ShouldBe(HttpStatusCode.OK, retry.Raw);
        retry.Data["stage"]!.GetValue<string>().ShouldBe(LoginStages.EnrollmentRequired);
        retry.Data["challengeToken"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();
        retry.Data["accessToken"].ShouldBeNull();
    }

    [Fact]
    public async Task RotateRecoveryCodes_ReplacesCodesAndUpdatesStatus()
    {
        await EnrollAdminAndEnableGlobalTwoFactorAsync();
        var login = await LoginHttpAsync(_alice.UserName, Password);
        login.Status.ShouldBe(HttpStatusCode.OK, login.Raw);
        var (secret, jwt, initialCodes) = await CompleteChallengeEnrollmentAsync(login.Data["challengeToken"]!.GetValue<string>());
        AdvanceTimestep();

        var rotated = await SendJwtAsync(jwt, HttpMethod.Post, "/api/v2/users/me/mfa/recovery-codes/rotate", new
        {
            currentPassword = Password,
            code = ComputeTotp(secret)
        });
        rotated.Status.ShouldBe(HttpStatusCode.OK, rotated.Raw);
        var newCodes = ReadStringList(rotated.Data["recoveryCodes"]);
        newCodes.Count.ShouldBe(TwoFactorAuthenticationSetting.DefaultRecoveryCodeCount);
        newCodes.Intersect(initialCodes).Any().ShouldBeFalse();

        var status = await SendJwtAsync(jwt, HttpMethod.Get, "/api/v2/users/me/mfa");
        status.Status.ShouldBe(HttpStatusCode.OK, status.Raw);
        status.Data["enabled"]!.GetValue<bool>().ShouldBeTrue();
        status.Data["unusedRecoveryCodeCount"]!.GetValue<int>().ShouldBe(newCodes.Count);
    }

    [Fact]
    public async Task DefaultOffBehavior_And_PreconditionEnforcement_FailClosed()
    {
        // 1. Default OFF state: admin sees requireTwoFactor=false, masterKeyReady=true, callerMfaEnabled=false.
        var initialSettings = await SendJwtAsync(_admin.Jwt, HttpMethod.Get, "/api/v2/authentication-settings");
        initialSettings.Status.ShouldBe(HttpStatusCode.OK, initialSettings.Raw);
        initialSettings.Data["requireTwoFactor"]!.GetValue<bool>().ShouldBeFalse();
        initialSettings.Data["twoFactorPolicyVersion"]!.GetValue<long>().ShouldBe(0);
        initialSettings.Data["twoFactorEnforcedAt"].ShouldBeNull();
        initialSettings.Data["masterKeyReady"]!.GetValue<bool>().ShouldBeTrue();
        initialSettings.Data["callerMfaEnabled"]!.GetValue<bool>().ShouldBeFalse();
        ReadStringList(initialSettings.Data["supportedFactorTypes"]).ShouldContain(MfaFactorTypes.Totp);

        // Regular user signs in directly with password and receives a working JWT.
        var aliceLogin = await LoginHttpAsync(_alice.UserName, Password);
        aliceLogin.Status.ShouldBe(HttpStatusCode.OK, aliceLogin.Raw);
        aliceLogin.Data["stage"]!.GetValue<string>().ShouldBe(LoginStages.Authenticated);
        aliceLogin.Data["mustChangePassword"]!.GetValue<bool>().ShouldBeFalse();
        aliceLogin.Data["challengeToken"].ShouldBeNull();
        var aliceToken = aliceLogin.Data["accessToken"]!.GetValue<string>();
        aliceToken.ShouldNotBeNullOrWhiteSpace();

        var aliceMe = await SendJwtAsync(aliceToken, HttpMethod.Get, "/api/v2/users/me");
        aliceMe.Status.ShouldBe(HttpStatusCode.OK, aliceMe.Raw);
        aliceMe.Data["userName"]!.GetValue<string>().ShouldBe(_alice.UserName);

        var aliceMfaStatus = await SendJwtAsync(aliceToken, HttpMethod.Get, "/api/v2/users/me/mfa");
        aliceMfaStatus.Status.ShouldBe(HttpStatusCode.OK, aliceMfaStatus.Raw);
        aliceMfaStatus.Data["enabled"]!.GetValue<bool>().ShouldBeFalse();
        aliceMfaStatus.Data["requiredByPolicy"]!.GetValue<bool>().ShouldBeFalse();
        aliceMfaStatus.Data["unusedRecoveryCodeCount"]!.GetValue<int>().ShouldBe(0);

        // Non-admin cannot read or update authentication settings.
        (await SendJwtAsync(aliceToken, HttpMethod.Get, "/api/v2/authentication-settings"))
            .Status.ShouldBe(HttpStatusCode.Forbidden);

        // 2. Precondition enforcement (fail-closed):
        // Admin who has NOT enrolled TOTP cannot enable global 2FA.
        var unenrolledEnable = await SendJwtAsync(_admin.Jwt, HttpMethod.Put, "/api/v2/authentication-settings", new
        {
            requireTwoFactor = true,
            operatorVerificationCode = "123456"
        });
        unenrolledEnable.Status.ShouldBe(HttpStatusCode.Conflict, unenrolledEnable.Raw);
        unenrolledEnable.ErrorKind.ShouldBe(MfaNotEnrolledException.ErrorKind);

        var settingsAfterFailedEnable = await SendJwtAsync(_admin.Jwt, HttpMethod.Get, "/api/v2/authentication-settings");
        settingsAfterFailedEnable.Status.ShouldBe(HttpStatusCode.OK, settingsAfterFailedEnable.Raw);
        settingsAfterFailedEnable.Data["requireTwoFactor"]!.GetValue<bool>().ShouldBeFalse();
        settingsAfterFailedEnable.Data["twoFactorPolicyVersion"]!.GetValue<long>().ShouldBe(0);

        // API key (even owned by an administrator) cannot toggle global 2FA policy.
        var adminApiKey = await CreateMyApiKeyAsync(_admin.Jwt, "admin-automation");
        var apiKeyEnable = await SendApiKeyAsync(adminApiKey, HttpMethod.Put, "/api/v2/authentication-settings", new
        {
            requireTwoFactor = true,
            operatorVerificationCode = "123456"
        });
        apiKeyEnable.Status.ShouldBe(HttpStatusCode.Forbidden, apiKeyEnable.Raw);
        apiKeyEnable.ErrorKind.ShouldBe(InteractiveSessionRequiredException.ErrorKind);
    }

    [Theory]
    [InlineData("br")]
    [InlineData("gzip")]
    public async Task MultiSchemeChallenge_CompressedResponseContainsOneSessionError(string encoding)
    {
        await EnrollAdminAndEnableGlobalTwoFactorAsync();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _alice.Jwt);
        request.Headers.AcceptEncoding.ParseAdd(encoding);
        using var response = await _fixture.Client.SendAsync(request);

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        response.Headers.WwwAuthenticate.ShouldHaveSingleItem().Scheme.ShouldBe("Bearer");
        response.Content.Headers.ContentEncoding.ShouldHaveSingleItem().ShouldBe(encoding);
        await using var compressed = await response.Content.ReadAsStreamAsync();
        await using Stream body = encoding == "br"
            ? new BrotliStream(compressed, CompressionMode.Decompress)
            : new GZipStream(compressed, CompressionMode.Decompress);
        using var json = await JsonDocument.ParseAsync(body);
        json.RootElement.GetProperty("errorKind").GetString().ShouldBe(TwoFactorErrorKinds.TwoFactorRequired);
    }

    [Fact]
    public async Task RateLimited_ExposesRetryAfterToAllowedOrigin_AndHonorsLegacyLoginEnvelope()
    {
        await EnrollAdminAndEnableGlobalTwoFactorAsync();
        var login = await LoginHttpAsync(_alice.UserName, Password);
        var challengeToken = login.Data["challengeToken"]!.GetValue<string>();
        await _fixture.Run<IMfaRateLimiter>(async limiter =>
        {
            for (var i = 0; i < TwoFactorAuthenticationSetting.DefaultRateLimitMaxAccountAttempts; i++)
                await limiter.RecordFailureAsync($"user:{_alice.Id}", null);
        });

        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v2/mfa-challenges/enrollment/start");
        request.Headers.Add("Origin", TwoFactorApiHostE2EFixture.AllowedOrigin);
        request.Content = new StringContent(JsonSerializer.Serialize(new { challengeToken }), Encoding.UTF8, "application/json");
        using var response = await _fixture.Client.SendAsync(request);
        response.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter?.Delta.ShouldBe(TimeSpan.FromSeconds(TwoFactorAuthenticationSetting.DefaultRateLimitBlockSeconds));
        response.Headers.GetValues("Access-Control-Allow-Origin").Single().ShouldBe(TwoFactorApiHostE2EFixture.AllowedOrigin);
        response.Headers.GetValues("Access-Control-Expose-Headers").ShouldContain("Retry-After");
        var error = JsonNode.Parse(await response.Content.ReadAsStringAsync());
        error["errorKind"]!.GetValue<string>().ShouldBe(TwoFactorErrorKinds.MfaRateLimited);

        var blocked = await LoginHttpAsync(_alice.UserName, Password);
        blocked.Status.ShouldBe(HttpStatusCode.OK);
        blocked.Body["code"]!.GetValue<int>().ShouldBe(429);
        blocked.ErrorKind.ShouldBe(TwoFactorErrorKinds.MfaRateLimited);
        blocked.Data.ShouldBeNull();
    }

    [Fact]
    public async Task SelfEnrollment_DistinguishesMissingAndExpiredSetup_AndNeverReplaysRedactedFields()
    {
        const string path = "/api/v2/users/me/mfa/enrollment";
        var missing = await SendJwtAsync(_alice.Jwt, HttpMethod.Post, $"{path}/confirm", new { code = "123456" });
        missing.Status.ShouldBe(HttpStatusCode.Unauthorized);
        missing.ErrorKind.ShouldBe(TwoFactorErrorKinds.MfaChallengeInvalid);

        var key = Guid.NewGuid().ToString("N");
        Task<ApiAnswer> StartAsync() => SendCoreAsync(request =>
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _alice.Jwt);
            request.Headers.Add("Idempotency-Key", key);
        }, HttpMethod.Post, $"{path}/start", new { currentPassword = Password });
        var initial = await StartAsync();
        initial.Status.ShouldBe(HttpStatusCode.OK, initial.Raw);
        var secret = initial.Data["manualEntryKey"]!.GetValue<string>();
        secret.ShouldNotBeNullOrWhiteSpace();
        _fixture.Clock.Advance(TimeSpan.FromSeconds(120));
        var retry = await StartAsync();
        retry.Status.ShouldBe(HttpStatusCode.OK, retry.Raw);
        retry.Data["manualEntryKey"]!.GetValue<string>().ShouldBe(secret);
        retry.Data["otpAuthUri"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();

        _fixture.Clock.Advance(TimeSpan.FromSeconds(TwoFactorAuthenticationSetting.DefaultChallengeLifetimeSeconds));
        var expired = await SendJwtAsync(_alice.Jwt, HttpMethod.Post, $"{path}/confirm", new { code = ComputeTotp(secret) });
        expired.Status.ShouldBe(HttpStatusCode.Gone);
        expired.ErrorKind.ShouldBe(TwoFactorErrorKinds.MfaChallengeExpired);
        var fresh = await StartAsync();
        fresh.Data["manualEntryKey"]!.GetValue<string>().ShouldNotBe(secret);
    }

    [Fact]
    public async Task ResetMfa_RejectsIneligibleCallersAndTargetsBeforeUsingTheOperatorCode()
    {
        var path = $"/api/v2/users/{_bob.Id}/mfa/reset";
        var body = new { operatorVerificationCode = "123456" };
        (await SendAnonymousAsync(HttpMethod.Post, path, body)).Status.ShouldBe(HttpStatusCode.Unauthorized);
        var denied = await SendJwtAsync(_alice.Jwt, HttpMethod.Post, path, body);
        denied.Status.ShouldBe(HttpStatusCode.Forbidden, denied.Raw);
        denied.ErrorKind.ShouldBeNull();
        denied.Body["missingPermission"]!.GetValue<string>().ShouldBe("UserEdit");
        var apiKey = await CreateMyApiKeyAsync(_admin.Jwt, "reset-test");
        var automation = await SendApiKeyAsync(apiKey, HttpMethod.Post, path, body);
        automation.Status.ShouldBe(HttpStatusCode.Forbidden);
        automation.ErrorKind.ShouldBe(InteractiveSessionRequiredException.ErrorKind);
        var unenrolled = await SendJwtAsync(_admin.Jwt, HttpMethod.Post, path, body);
        unenrolled.Status.ShouldBe(HttpStatusCode.Conflict);
        unenrolled.ErrorKind.ShouldBe(TwoFactorErrorKinds.MfaNotEnrolled);

        var (secret, jwt) = await EnrollAdminAndEnableGlobalTwoFactorAsync();
        AdvanceTimestep();
        var code = ComputeTotp(secret);
        Task<ApiAnswer> ResetAsync(int id) => SendJwtAsync(jwt, HttpMethod.Post, $"/api/v2/users/{id}/mfa/reset",
            new { operatorVerificationCode = code });
        (await SendJwtAsync(jwt, HttpMethod.Post, path, new { })).Status.ShouldBe(HttpStatusCode.BadRequest);
        (await ResetAsync(int.MaxValue)).Status.ShouldBe(HttpStatusCode.NotFound);
        var self = await ResetAsync(_admin.Id);
        self.Status.ShouldBe(HttpStatusCode.Conflict);
        self.ErrorKind.ShouldBe(TwoFactorErrorKinds.MfaSelfResetNotAllowed);
        await _fixture.Run<IRepository>(r => r.ExecuteUpdateAsync<UserAccount>(u => u.Id == _alice.Id, s => s.SetProperty(u => u.IsService, true)));
        var service = await ResetAsync(_alice.Id);
        service.Status.ShouldBe(HttpStatusCode.BadRequest);
        service.ErrorKind.ShouldBe(TwoFactorErrorKinds.MfaNotSupportedForAccount);
        var wrong = await SendJwtAsync(jwt, HttpMethod.Post, path, new { operatorVerificationCode = ComputeWrongTotp(secret) });
        wrong.Status.ShouldBe(HttpStatusCode.Unauthorized);
        wrong.ErrorKind.ShouldBe(TwoFactorErrorKinds.MfaVerificationFailed);
        (await ResetAsync(_bob.Id)).Status.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task FullLifecycle_EnableGlobal2FA_InstantKickoff_ForcedEnrollment_Replay_Recovery_AdminReset_AndDisable()
    {
        // Pre-enforcement: Alice has both an active password-only JWT and an API key.
        var alicePwdJwt = _alice.Jwt;
        var aliceApiKey = await CreateMyApiKeyAsync(alicePwdJwt, "alice-ci-key");

        (await SendJwtAsync(alicePwdJwt, HttpMethod.Get, "/api/v2/users/me"))
            .Status.ShouldBe(HttpStatusCode.OK);
        (await SendApiKeyAsync(aliceApiKey, HttpMethod.Get, "/api/v2/users/me"))
            .Status.ShouldBe(HttpStatusCode.OK);

        // 3. Admin self-enrollment requires current password (and is idempotent within the same session) -> pre-enrollment JWT revoked immediately.
        var adminPwdJwt = _admin.Jwt;
        var adminMissingPwd = await SendJwtAsync(adminPwdJwt, HttpMethod.Post, "/api/v2/users/me/mfa/enrollment/start", new { });
        adminMissingPwd.Status.ShouldBe(HttpStatusCode.BadRequest, adminMissingPwd.Raw);

        var adminWrongPwd = await SendJwtAsync(adminPwdJwt, HttpMethod.Post, "/api/v2/users/me/mfa/enrollment/start", new { currentPassword = "WrongPassword123!" });
        adminWrongPwd.Status.ShouldBe(HttpStatusCode.Unauthorized, adminWrongPwd.Raw);

        var adminStart1 = await SendJwtAsync(adminPwdJwt, HttpMethod.Post, "/api/v2/users/me/mfa/enrollment/start", new { currentPassword = Password });
        adminStart1.Status.ShouldBe(HttpStatusCode.OK, adminStart1.Raw);
        var adminSecret = adminStart1.Data["manualEntryKey"]!.GetValue<string>();
        var adminOtpAuthUri = adminStart1.Data["otpAuthUri"]!.GetValue<string>();
        adminSecret.ShouldNotBeNullOrWhiteSpace();
        adminOtpAuthUri.ShouldStartWith("otpauth://totp/");
        adminOtpAuthUri.ShouldContain(adminSecret);

        // Repeated start call is idempotent and returns the exact same pending secret and URI.
        var adminStart2 = await SendJwtAsync(adminPwdJwt, HttpMethod.Post, "/api/v2/users/me/mfa/enrollment/start", new { currentPassword = Password });
        adminStart2.Status.ShouldBe(HttpStatusCode.OK, adminStart2.Raw);
        adminStart2.Data["manualEntryKey"]!.GetValue<string>().ShouldBe(adminSecret);
        adminStart2.Data["otpAuthUri"]!.GetValue<string>().ShouldBe(adminOtpAuthUri);

        var adminConfirm = await SendJwtAsync(adminPwdJwt, HttpMethod.Post, "/api/v2/users/me/mfa/enrollment/confirm", new
        {
            code = ComputeTotp(adminSecret)
        });
        adminConfirm.Status.ShouldBe(HttpStatusCode.OK, adminConfirm.Raw);
        adminConfirm.Data["stage"]!.GetValue<string>().ShouldBe(LoginStages.Authenticated);
        adminConfirm.Data["factorType"]!.GetValue<string>().ShouldBe(MfaFactorTypes.Totp);
        var adminMfaJwt = adminConfirm.Data["accessToken"]!.GetValue<string>();
        adminMfaJwt.ShouldNotBeNullOrWhiteSpace();
        var adminRecoveryCodes = ReadStringList(adminConfirm.Data["recoveryCodes"]);
        adminRecoveryCodes.Count.ShouldBe(TwoFactorAuthenticationSetting.DefaultRecoveryCodeCount);
        adminRecoveryCodes.Distinct(StringComparer.Ordinal).Count().ShouldBe(adminRecoveryCodes.Count);

        // Admin's old pre-enrollment password-only JWT is IMMEDIATELY rejected with SessionRevoked.
        var oldAdminMe = await SendJwtAsync(adminPwdJwt, HttpMethod.Get, "/api/v2/users/me");
        oldAdminMe.Status.ShouldBe(HttpStatusCode.Unauthorized, oldAdminMe.Raw);
        oldAdminMe.ErrorKind.ShouldBe(TwoFactorErrorKinds.SessionRevoked);

        // Admin's upgraded MFA JWT works immediately.
        (await SendJwtAsync(adminMfaJwt, HttpMethod.Get, "/api/v2/users/me"))
            .Status.ShouldBe(HttpStatusCode.OK);

        // Enable global 2FA with fresh admin TOTP timestep.
        AdvanceTimestep();
        var enablePolicy = await SendJwtAsync(adminMfaJwt, HttpMethod.Put, "/api/v2/authentication-settings", new
        {
            requireTwoFactor = true,
            operatorVerificationCode = ComputeTotp(adminSecret)
        });
        enablePolicy.Status.ShouldBe(HttpStatusCode.OK, enablePolicy.Raw);
        enablePolicy.Data["requireTwoFactor"]!.GetValue<bool>().ShouldBeTrue();
        enablePolicy.Data["twoFactorPolicyVersion"]!.GetValue<long>().ShouldBe(1);
        enablePolicy.Data["twoFactorEnforcedAt"].ShouldNotBeNull();
        enablePolicy.Data["masterKeyReady"]!.GetValue<bool>().ShouldBeTrue();
        enablePolicy.Data["callerMfaEnabled"]!.GetValue<bool>().ShouldBeTrue();
        enablePolicy.Data["enrolledUserCount"]!.GetValue<int>().ShouldBeGreaterThanOrEqualTo(1);

        // CORE REQUIREMENT: Alice's existing password-only JWT is IMMEDIATELY kicked out with 401 TwoFactorRequired.
        var kickedOutAlice = await SendJwtAsync(alicePwdJwt, HttpMethod.Get, "/api/v2/users/me");
        kickedOutAlice.Status.ShouldBe(HttpStatusCode.Unauthorized, kickedOutAlice.Raw);
        kickedOutAlice.ErrorKind.ShouldBe(TwoFactorErrorKinds.TwoFactorRequired);

        // Alice's API key is UNAFFECTED and still returns 200 OK.
        var aliceKeyStillWorks = await SendApiKeyAsync(aliceApiKey, HttpMethod.Get, "/api/v2/users/me");
        aliceKeyStillWorks.Status.ShouldBe(HttpStatusCode.OK, aliceKeyStillWorks.Raw);

        // Admin's MFA-verified JWT stays active and still returns 200 OK.
        var adminMfaStillWorks = await SendJwtAsync(adminMfaJwt, HttpMethod.Get, "/api/v2/users/me");
        adminMfaStillWorks.Status.ShouldBe(HttpStatusCode.OK, adminMfaStillWorks.Raw);

        // 4. Forced re-login & enrollment flow for kicked-out user (Alice).
        var aliceForcedLogin = await LoginHttpAsync(_alice.UserName, Password);
        aliceForcedLogin.Status.ShouldBe(HttpStatusCode.OK, aliceForcedLogin.Raw);
        aliceForcedLogin.Data["stage"]!.GetValue<string>().ShouldBe(LoginStages.EnrollmentRequired);
        aliceForcedLogin.Data["accessToken"].ShouldBeNull();
        var aliceEnrollChallenge = aliceForcedLogin.Data["challengeToken"]!.GetValue<string>();
        aliceEnrollChallenge.ShouldNotBeNullOrWhiteSpace();

        // Purpose separation: an enrollment challenge cannot be submitted to /verify.
        var wrongPurposeVerify = await SendAnonymousAsync(HttpMethod.Post, "/api/v2/mfa-challenges/verify", new
        {
            challengeToken = aliceEnrollChallenge,
            code = "123456"
        });
        wrongPurposeVerify.Status.ShouldBe(HttpStatusCode.Unauthorized, wrongPurposeVerify.Raw);
        wrongPurposeVerify.ErrorKind.ShouldBe(MfaChallengeInvalidException.ErrorKind);

        var aliceEnrollStart = await SendAnonymousAsync(HttpMethod.Post, "/api/v2/mfa-challenges/enrollment/start", new
        {
            challengeToken = aliceEnrollChallenge,
            factorType = MfaFactorTypes.Totp
        });
        aliceEnrollStart.Status.ShouldBe(HttpStatusCode.OK, aliceEnrollStart.Raw);
        var aliceSecret = aliceEnrollStart.Data["manualEntryKey"]!.GetValue<string>();
        aliceSecret.ShouldNotBeNullOrWhiteSpace();
        aliceEnrollStart.Data["otpAuthUri"]!.GetValue<string>().ShouldStartWith("otpauth://totp/");

        // Wrong TOTP code fails with 401 MfaVerificationFailed.
        var aliceWrongConfirm = await SendAnonymousAsync(HttpMethod.Post, "/api/v2/mfa-challenges/enrollment/confirm", new
        {
            challengeToken = aliceEnrollChallenge,
            code = ComputeWrongTotp(aliceSecret)
        });
        aliceWrongConfirm.Status.ShouldBe(HttpStatusCode.Unauthorized, aliceWrongConfirm.Raw);
        aliceWrongConfirm.ErrorKind.ShouldBe(MfaVerificationFailedException.ErrorKind);

        // Valid TOTP completes enrollment and issues MFA JWT + recovery codes.
        var aliceEnrollCode = ComputeTotp(aliceSecret);
        var aliceConfirm = await SendAnonymousAsync(HttpMethod.Post, "/api/v2/mfa-challenges/enrollment/confirm", new
        {
            challengeToken = aliceEnrollChallenge,
            code = aliceEnrollCode
        });
        aliceConfirm.Status.ShouldBe(HttpStatusCode.OK, aliceConfirm.Raw);
        aliceConfirm.Data["stage"]!.GetValue<string>().ShouldBe(LoginStages.Authenticated);
        var aliceMfaJwt = aliceConfirm.Data["accessToken"]!.GetValue<string>();
        aliceMfaJwt.ShouldNotBeNullOrWhiteSpace();
        var aliceRecoveryCodes = ReadStringList(aliceConfirm.Data["recoveryCodes"]);
        aliceRecoveryCodes.Count.ShouldBe(TwoFactorAuthenticationSetting.DefaultRecoveryCodeCount);

        // Anonymous HTTP enrollment must still attribute the real user id and username in the audit event.
        var enrollAudit = await _fixture.Run<IRepository, Event>(r => r
            .QueryNoTracking<Event>(e => e.DocumentId == _alice.Id && e.Category == EventCategory.UserTwoFactorEnrolled)
            .OrderByDescending(e => e.Id)
            .FirstAsync());
        enrollAudit.UserId.ShouldBe(_alice.Id);
        enrollAudit.Username.ShouldBe(_alice.UserName);

        // Single-use challenge: reusing the consumed enrollment challenge fails with 401 MfaChallengeInvalid.
        var replayChallenge = await SendAnonymousAsync(HttpMethod.Post, "/api/v2/mfa-challenges/enrollment/confirm", new
        {
            challengeToken = aliceEnrollChallenge,
            code = aliceEnrollCode
        });
        replayChallenge.Status.ShouldBe(HttpStatusCode.Unauthorized, replayChallenge.Raw);
        replayChallenge.ErrorKind.ShouldBe(MfaChallengeInvalidException.ErrorKind);

        // Alice's new MFA JWT accesses protected endpoints cleanly.
        (await SendJwtAsync(aliceMfaJwt, HttpMethod.Get, "/api/v2/users/me"))
            .Status.ShouldBe(HttpStatusCode.OK);

        // Self-disable while global policy is ON is forbidden (409 MfaDisableForbiddenByPolicy).
        var disableWhileEnforced = await SendJwtAsync(aliceMfaJwt, HttpMethod.Post, "/api/v2/users/me/mfa/disable", new
        {
            currentPassword = Password,
            code = aliceEnrollCode
        });
        disableWhileEnforced.Status.ShouldBe(HttpStatusCode.Conflict, disableWhileEnforced.Raw);
        disableWhileEnforced.ErrorKind.ShouldBe(MfaDisableForbiddenByPolicyException.ErrorKind);

        // 5. Subsequent TOTP login + replay protection + recovery code re-enrollment.
        var aliceTotpLogin = await LoginHttpAsync(_alice.UserName, Password);
        aliceTotpLogin.Status.ShouldBe(HttpStatusCode.OK, aliceTotpLogin.Raw);
        aliceTotpLogin.Data["stage"]!.GetValue<string>().ShouldBe(LoginStages.MfaRequired);
        aliceTotpLogin.Data["accessToken"].ShouldBeNull();
        var aliceVerifyChallenge = aliceTotpLogin.Data["challengeToken"]!.GetValue<string>();

        // Replaying the exact same TOTP timestep accepted during enrollment is rejected.
        var replayTotp = await SendAnonymousAsync(HttpMethod.Post, "/api/v2/mfa-challenges/verify", new
        {
            challengeToken = aliceVerifyChallenge,
            code = aliceEnrollCode
        });
        replayTotp.Status.ShouldBe(HttpStatusCode.Unauthorized, replayTotp.Raw);
        replayTotp.ErrorKind.ShouldBe(MfaVerificationFailedException.ErrorKind);

        // Next timestep succeeds and issues a valid MFA JWT.
        var aliceVerified = await SendAnonymousAsync(HttpMethod.Post, "/api/v2/mfa-challenges/verify", new
        {
            challengeToken = aliceVerifyChallenge,
            code = ComputeTotp(aliceSecret, stepOffset: 1)
        });
        aliceVerified.Status.ShouldBe(HttpStatusCode.OK, aliceVerified.Raw);
        aliceVerified.Data["stage"]!.GetValue<string>().ShouldBe(LoginStages.Authenticated);
        var aliceSessionJwt = aliceVerified.Data["accessToken"]!.GetValue<string>();
        aliceSessionJwt.ShouldNotBeNullOrWhiteSpace();
        (await SendJwtAsync(aliceSessionJwt, HttpMethod.Get, "/api/v2/users/me"))
            .Status.ShouldBe(HttpStatusCode.OK);

        // Recovery code login revokes active factor + previous MFA JWT and forces re-enrollment without a JWT.
        var aliceRecoveryLogin = await LoginHttpAsync(_alice.UserName, Password);
        aliceRecoveryLogin.Status.ShouldBe(HttpStatusCode.OK, aliceRecoveryLogin.Raw);
        aliceRecoveryLogin.Data["stage"]!.GetValue<string>().ShouldBe(LoginStages.MfaRequired);
        var aliceRecoveryChallenge = aliceRecoveryLogin.Data["challengeToken"]!.GetValue<string>();

        var recoveryUsed = await SendAnonymousAsync(HttpMethod.Post, "/api/v2/mfa-challenges/verify", new
        {
            challengeToken = aliceRecoveryChallenge,
            recoveryCode = aliceRecoveryCodes[0]
        });
        recoveryUsed.Status.ShouldBe(HttpStatusCode.OK, recoveryUsed.Raw);
        recoveryUsed.Data["stage"]!.GetValue<string>().ShouldBe(LoginStages.EnrollmentRequired);
        recoveryUsed.Data["accessToken"].ShouldBeNull();
        var aliceReEnrollChallenge = recoveryUsed.Data["challengeToken"]!.GetValue<string>();
        aliceReEnrollChallenge.ShouldNotBeNullOrWhiteSpace();

        // Anonymous HTTP recovery-code sign-in must attribute the real user id and username in the audit event.
        var recoveryAudit = await _fixture.Run<IRepository, Event>(r => r
            .QueryNoTracking<Event>(e => e.DocumentId == _alice.Id && e.Category == EventCategory.UserRecoveryCodeUsed)
            .OrderByDescending(e => e.Id)
            .FirstAsync());
        recoveryAudit.UserId.ShouldBe(_alice.Id);
        recoveryAudit.Username.ShouldBe(_alice.UserName);

        // Alice's previous MFA JWT is IMMEDIATELY revoked after recovery code use.
        var revokedAfterRecovery = await SendJwtAsync(aliceSessionJwt, HttpMethod.Get, "/api/v2/users/me");
        revokedAfterRecovery.Status.ShouldBe(HttpStatusCode.Unauthorized, revokedAfterRecovery.Raw);
        revokedAfterRecovery.ErrorKind.ShouldBe(TwoFactorErrorKinds.SessionRevoked);

        // Re-enrolling restores Alice's MFA access with a fresh secret.
        AdvanceTimestep();
        var (aliceSecret2, aliceRestoredJwt, _) = await CompleteChallengeEnrollmentAsync(aliceReEnrollChallenge);
        (await SendJwtAsync(aliceRestoredJwt, HttpMethod.Get, "/api/v2/users/me"))
            .Status.ShouldBe(HttpStatusCode.OK);

        // 7. Admin MFA reset + immediate session revocation for Bob.
        var bobForcedLogin = await LoginHttpAsync(_bob.UserName, Password);
        bobForcedLogin.Data["stage"]!.GetValue<string>().ShouldBe(LoginStages.EnrollmentRequired);
        var (_, bobMfaJwt, _) = await CompleteChallengeEnrollmentAsync(bobForcedLogin.Data["challengeToken"]!.GetValue<string>());
        (await SendJwtAsync(bobMfaJwt, HttpMethod.Get, "/api/v2/users/me"))
            .Status.ShouldBe(HttpStatusCode.OK);

        AdvanceTimestep();
        // Only the route identifies the target, even when the query and body name other users.
        var resetBob = await SendJwtAsync(adminMfaJwt, HttpMethod.Post, $"/api/v2/users/{_bob.Id}/mfa/reset?userId={_admin.Id}", new
        {
            userId = _alice.Id,
            operatorVerificationCode = ComputeTotp(adminSecret)
        });
        resetBob.Status.ShouldBe(HttpStatusCode.OK, resetBob.Raw);

        var resetAudit = await _fixture.Run<IRepository, Event>(r => r
            .QueryNoTracking<Event>(e => e.Category == EventCategory.UserTwoFactorReset && e.UserId == _admin.Id)
            .SingleAsync());
        resetAudit.DocumentId.ShouldBe(_bob.Id);
        (await SendJwtAsync(aliceRestoredJwt, HttpMethod.Get, "/api/v2/users/me"))
            .Status.ShouldBe(HttpStatusCode.OK);

        // Bob's existing MFA JWT is IMMEDIATELY rejected with SessionRevoked.
        var revokedBob = await SendJwtAsync(bobMfaJwt, HttpMethod.Get, "/api/v2/users/me");
        revokedBob.Status.ShouldBe(HttpStatusCode.Unauthorized, revokedBob.Raw);
        revokedBob.ErrorKind.ShouldBe(TwoFactorErrorKinds.SessionRevoked);

        // Bob logging in again under enforced policy is sent to enrollment-required.
        var bobAfterResetLogin = await LoginHttpAsync(_bob.UserName, Password);
        bobAfterResetLogin.Status.ShouldBe(HttpStatusCode.OK, bobAfterResetLogin.Raw);
        bobAfterResetLogin.Data["stage"]!.GetValue<string>().ShouldBe(LoginStages.EnrollmentRequired);
        bobAfterResetLogin.Data["accessToken"].ShouldBeNull();

        // 8. Disabling global 2FA preserves existing enrollments and allows unenrolled users + self-disable.
        AdvanceTimestep();
        var disablePolicy = await SendJwtAsync(adminMfaJwt, HttpMethod.Put, "/api/v2/authentication-settings", new
        {
            requireTwoFactor = false,
            operatorVerificationCode = ComputeTotp(adminSecret)
        });
        disablePolicy.Status.ShouldBe(HttpStatusCode.OK, disablePolicy.Raw);
        disablePolicy.Data["requireTwoFactor"]!.GetValue<bool>().ShouldBeFalse();
        disablePolicy.Data["twoFactorPolicyVersion"]!.GetValue<long>().ShouldBe(2);

        // Unenrolled Bob now logs in directly with password only.
        var bobDirectLogin = await LoginHttpAsync(_bob.UserName, Password);
        bobDirectLogin.Status.ShouldBe(HttpStatusCode.OK, bobDirectLogin.Raw);
        bobDirectLogin.Data["stage"]!.GetValue<string>().ShouldBe(LoginStages.Authenticated);
        bobDirectLogin.Data["accessToken"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();

        // Already-enrolled Alice STILL requires TOTP (existing enrollment preserved).
        var aliceStillTotp = await LoginHttpAsync(_alice.UserName, Password);
        aliceStillTotp.Status.ShouldBe(HttpStatusCode.OK, aliceStillTotp.Raw);
        aliceStillTotp.Data["stage"]!.GetValue<string>().ShouldBe(LoginStages.MfaRequired);
        aliceStillTotp.Data["accessToken"].ShouldBeNull();

        AdvanceTimestep();
        var aliceReVerified = await SendAnonymousAsync(HttpMethod.Post, "/api/v2/mfa-challenges/verify", new
        {
            challengeToken = aliceStillTotp.Data["challengeToken"]!.GetValue<string>(),
            code = ComputeTotp(aliceSecret2)
        });
        aliceReVerified.Status.ShouldBe(HttpStatusCode.OK, aliceReVerified.Raw);
        var aliceVerifiedJwt = aliceReVerified.Data["accessToken"]!.GetValue<string>();

        // Now that global policy is OFF, Alice can disable her own MFA with current password + TOTP.
        AdvanceTimestep();
        var aliceSelfDisable = await SendJwtAsync(aliceVerifiedJwt, HttpMethod.Post, "/api/v2/users/me/mfa/disable", new
        {
            currentPassword = Password,
            code = ComputeTotp(aliceSecret2)
        });
        aliceSelfDisable.Status.ShouldBe(HttpStatusCode.OK, aliceSelfDisable.Raw);

        // Subsequent login for Alice succeeds directly without TOTP.
        var aliceFinalLogin = await LoginHttpAsync(_alice.UserName, Password);
        aliceFinalLogin.Status.ShouldBe(HttpStatusCode.OK, aliceFinalLogin.Raw);
        aliceFinalLogin.Data["stage"]!.GetValue<string>().ShouldBe(LoginStages.Authenticated);
        aliceFinalLogin.Data["accessToken"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task MustChangePassword_EnrolledUserVerifiesExistingFactorBeforeGettingToken()
    {
        var (_, adminJwt) = await EnrollAdminAndEnableGlobalTwoFactorAsync();
        var first = await LoginHttpAsync(_bob.UserName, Password);
        var (secret, _, _) = await CompleteChallengeEnrollmentAsync(first.Data["challengeToken"]!.GetValue<string>());
        var reset = await SendJwtAsync(adminJwt, HttpMethod.Post, $"/api/v2/users/{_bob.Id}/password", new { newPassword = "TempPassword123!" });
        reset.Status.ShouldBe(HttpStatusCode.OK, reset.Raw);
        var login = await LoginHttpAsync(_bob.UserName, "TempPassword123!");
        login.Data["stage"]!.GetValue<string>().ShouldBe(LoginStages.PasswordChangeRequired);
        login.Data["accessToken"].ShouldBeNull();
        var changed = await SendAnonymousAsync(HttpMethod.Post, "/api/v2/mfa-challenges/password/complete", new
        {
            challengeToken = login.Data["challengeToken"]!.GetValue<string>(),
            newPassword = "FinalPassword123!"
        });
        changed.Status.ShouldBe(HttpStatusCode.OK, changed.Raw);
        changed.Data["stage"]!.GetValue<string>().ShouldBe(LoginStages.MfaRequired);
        changed.Data["accessToken"].ShouldBeNull();
        AdvanceTimestep();
        var verified = await SendAnonymousAsync(HttpMethod.Post, "/api/v2/mfa-challenges/verify", new
        {
            challengeToken = changed.Data["challengeToken"]!.GetValue<string>(),
            code = ComputeTotp(secret)
        });
        verified.Status.ShouldBe(HttpStatusCode.OK, verified.Raw);
        var me = await SendJwtAsync(verified.Data["accessToken"]!.GetValue<string>(), HttpMethod.Get, "/api/v2/users/me");
        me.Data["userName"]!.GetValue<string>().ShouldBe(_bob.UserName);
    }

    [Fact]
    public async Task MustChangePassword_OrderingEnforcement_RequiresPasswordChangeBeforeMfaEnrollment()
    {
        var (_, adminMfaJwt) = await EnrollAdminAndEnableGlobalTwoFactorAsync();

        // 6. Admin resets Bob's password (sets MustChangePassword=true and bumps SignInVersion).
        const string tempPassword = "TempPassword123!";
        const string finalPassword = "FinalStrongPassword123!";

        var adminResetPassword = await SendJwtAsync(adminMfaJwt, HttpMethod.Post, $"/api/v2/users/{_bob.Id}/password", new
        {
            newPassword = tempPassword
        });
        adminResetPassword.Status.ShouldBe(HttpStatusCode.OK, adminResetPassword.Raw);

        // Bob's prior JWT is revoked immediately.
        var bobOldMe = await SendJwtAsync(_bob.Jwt, HttpMethod.Get, "/api/v2/users/me");
        bobOldMe.Status.ShouldBe(HttpStatusCode.Unauthorized, bobOldMe.Raw);
        bobOldMe.ErrorKind.ShouldBe(TwoFactorErrorKinds.SessionRevoked);

        // Bob logs in with temporary password -> password-change-required (no JWT yet).
        var bobLogin = await LoginHttpAsync(_bob.UserName, tempPassword);
        bobLogin.Status.ShouldBe(HttpStatusCode.OK, bobLogin.Raw);
        bobLogin.Data["stage"]!.GetValue<string>().ShouldBe(LoginStages.PasswordChangeRequired);
        bobLogin.Data["mustChangePassword"]!.GetValue<bool>().ShouldBeTrue();
        bobLogin.Data["accessToken"].ShouldBeNull();
        var pwdChallenge = bobLogin.Data["challengeToken"]!.GetValue<string>();
        pwdChallenge.ShouldNotBeNullOrWhiteSpace();

        // Cannot bypass password change by passing the password_change challenge to enrollment/start.
        var bypassAttempt = await SendAnonymousAsync(HttpMethod.Post, "/api/v2/mfa-challenges/enrollment/start", new
        {
            challengeToken = pwdChallenge
        });
        bypassAttempt.Status.ShouldBe(HttpStatusCode.Unauthorized, bypassAttempt.Raw);
        bypassAttempt.ErrorKind.ShouldBe(MfaChallengeInvalidException.ErrorKind);

        // Validation must leave the same challenge available for the corrected password below.
        foreach (var newPassword in new[] { "", "      ", "aB5!x" })
        {
            var invalid = await SendAnonymousAsync(HttpMethod.Post, "/api/v2/mfa-challenges/password/complete", new
            {
                challengeToken = pwdChallenge,
                newPassword
            });

            invalid.Status.ShouldBe(HttpStatusCode.BadRequest, invalid.Raw);
            var error = invalid.Body["fieldErrors"]!.AsArray().ShouldHaveSingleItem();
            error!["field"]!.GetValue<string>().ShouldBe(nameof(CompletePasswordChangeChallengeCommand.NewPassword));
            error["message"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();
            invalid.Raw.ShouldNotContain(pwdChallenge);
            if (!string.IsNullOrWhiteSpace(newPassword)) invalid.Raw.ShouldNotContain(newPassword);
        }

        // Complete password change -> transitions directly to enrollment-required (still no JWT!).
        var pwdCompleted = await SendAnonymousAsync(HttpMethod.Post, "/api/v2/mfa-challenges/password/complete", new
        {
            challengeToken = pwdChallenge,
            newPassword = finalPassword
        });
        pwdCompleted.Status.ShouldBe(HttpStatusCode.OK, pwdCompleted.Raw);
        pwdCompleted.Data["stage"]!.GetValue<string>().ShouldBe(LoginStages.EnrollmentRequired);
        pwdCompleted.Data["mustChangePassword"]!.GetValue<bool>().ShouldBeFalse();
        pwdCompleted.Data["accessToken"].ShouldBeNull();
        var enrollChallenge = pwdCompleted.Data["challengeToken"]!.GetValue<string>();
        enrollChallenge.ShouldNotBeNullOrWhiteSpace();

        // Password-change challenge is single-use and cannot be replayed.
        var replayPwdChallenge = await SendAnonymousAsync(HttpMethod.Post, "/api/v2/mfa-challenges/password/complete", new
        {
            challengeToken = pwdChallenge,
            newPassword = "AnotherPassword123!"
        });
        replayPwdChallenge.Status.ShouldBe(HttpStatusCode.Unauthorized, replayPwdChallenge.Raw);
        replayPwdChallenge.ErrorKind.ShouldBe(MfaChallengeInvalidException.ErrorKind);

        // Completing enrollment issues Bob's MFA-verified JWT.
        var (_, bobMfaJwt, bobRecoveryCodes) = await CompleteChallengeEnrollmentAsync(enrollChallenge);
        bobRecoveryCodes.Count.ShouldBe(TwoFactorAuthenticationSetting.DefaultRecoveryCodeCount);
        (await SendJwtAsync(bobMfaJwt, HttpMethod.Get, "/api/v2/users/me"))
            .Status.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ChallengeExpiry_And_AttemptCapLockout_EnforcedDeterministically()
    {
        await EnrollAdminAndEnableGlobalTwoFactorAsync();

        // Challenge expiry via deterministic clock advance.
        var aliceLogin = await LoginHttpAsync(_alice.UserName, Password);
        aliceLogin.Data["stage"]!.GetValue<string>().ShouldBe(LoginStages.EnrollmentRequired);
        var expiringChallenge = aliceLogin.Data["challengeToken"]!.GetValue<string>();

        _fixture.Clock.Advance(TimeSpan.FromSeconds(TwoFactorAuthenticationSetting.DefaultChallengeLifetimeSeconds + 5));

        var expiredAttempt = await SendAnonymousAsync(HttpMethod.Post, "/api/v2/mfa-challenges/enrollment/start", new
        {
            challengeToken = expiringChallenge
        });
        expiredAttempt.Status.ShouldBe(HttpStatusCode.Gone, expiredAttempt.Raw);
        expiredAttempt.ErrorKind.ShouldBe(MfaChallengeExpiredException.ErrorKind);

        // Per-challenge attempt cap lockout (DefaultMaxChallengeAttempts = 5).
        var bobLogin = await LoginHttpAsync(_bob.UserName, Password);
        bobLogin.Data["stage"]!.GetValue<string>().ShouldBe(LoginStages.EnrollmentRequired);
        var lockedChallenge = bobLogin.Data["challengeToken"]!.GetValue<string>();

        var bobStart = await SendAnonymousAsync(HttpMethod.Post, "/api/v2/mfa-challenges/enrollment/start", new
        {
            challengeToken = lockedChallenge
        });
        bobStart.Status.ShouldBe(HttpStatusCode.OK, bobStart.Raw);
        var bobSecret = bobStart.Data["manualEntryKey"]!.GetValue<string>();
        var wrongCode = ComputeWrongTotp(bobSecret);

        for (var i = 0; i < TwoFactorAuthenticationSetting.DefaultMaxChallengeAttempts; i++)
        {
            var failed = await SendAnonymousAsync(HttpMethod.Post, "/api/v2/mfa-challenges/enrollment/confirm", new
            {
                challengeToken = lockedChallenge,
                code = wrongCode
            });
            failed.Status.ShouldBe(HttpStatusCode.Unauthorized, failed.Raw);
            failed.ErrorKind.ShouldBe(MfaVerificationFailedException.ErrorKind);
        }

        // Next attempt (even with a valid TOTP code) is rejected with 429 MfaChallengeLocked.
        var locked = await SendAnonymousAsync(HttpMethod.Post, "/api/v2/mfa-challenges/enrollment/confirm", new
        {
            challengeToken = lockedChallenge,
            code = ComputeTotp(bobSecret)
        });
        locked.Status.ShouldBe(HttpStatusCode.TooManyRequests, locked.Raw);
        locked.ErrorKind.ShouldBe(MfaChallengeLockedException.ErrorKind);
    }

    [Fact]
    public async Task LoginVerify_TokenGenerationFails_RollsBackChallengeAndTimestepSoRetrySucceeds()
    {
        await EnrollAdminAndEnableGlobalTwoFactorAsync();
        var enrollLogin = await LoginHttpAsync(_alice.UserName, Password);
        var (secret, _, _) = await CompleteChallengeEnrollmentAsync(enrollLogin.Data["challengeToken"]!.GetValue<string>());

        AdvanceTimestep();
        var login = await LoginHttpAsync(_alice.UserName, Password);
        var challengeToken = login.Data["challengeToken"]!.GetValue<string>();
        var validCode = ComputeTotp(secret);

        var failingTokens = Substitute.For<IUserTokenService>();
        var failure = new InvalidOperationException("Token signing failed");
        failingTokens.GenerateMfaToken(Arg.Any<UserAccount>(), Arg.Any<VerifiedMfaSession>()).Returns(_ => throw failure);

        var error = await Should.ThrowAsync<InvalidOperationException>(() =>
            _fixture.Run<IMfaLoginChallengeService, LoginResponseData>(
                service => service.VerifyLoginChallengeAsync(new VerifyMfaChallengeCommand { ChallengeToken = challengeToken, Code = validCode }),
                builder => builder.RegisterInstance(failingTokens).As<IUserTokenService>()));
        error.ShouldBeSameAs(failure);

        // Same challenge AND same TOTP code must still succeed after rollback!
        var retry = await SendAnonymousAsync(HttpMethod.Post, "/api/v2/mfa-challenges/verify", new
        {
            challengeToken,
            code = validCode
        });
        retry.Status.ShouldBe(HttpStatusCode.OK, retry.Raw);
        retry.Data["stage"]!.GetValue<string>().ShouldBe(LoginStages.Authenticated);
        retry.Data["accessToken"]!.GetValue<string>().ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task SelfPasswordChange_AfterDisablingMfa_DoesNotReMintMfaClaims()
    {
        // Alice enrolls MFA while policy is OFF, gets an MFA JWT, then disables MFA.
        var start = await SendJwtAsync(_alice.Jwt, HttpMethod.Post, "/api/v2/users/me/mfa/enrollment/start", new { currentPassword = Password });
        start.Status.ShouldBe(HttpStatusCode.OK, start.Raw);
        var secret = start.Data["manualEntryKey"]!.GetValue<string>();

        var confirm = await SendJwtAsync(_alice.Jwt, HttpMethod.Post, "/api/v2/users/me/mfa/enrollment/confirm", new { code = ComputeTotp(secret) });
        confirm.Status.ShouldBe(HttpStatusCode.OK, confirm.Raw);
        var mfaJwt = confirm.Data["accessToken"]!.GetValue<string>();

        AdvanceTimestep();
        var disabled = await SendJwtAsync(mfaJwt, HttpMethod.Post, "/api/v2/users/me/mfa/disable", new
        {
            currentPassword = Password,
            code = ComputeTotp(secret)
        });
        disabled.Status.ShouldBe(HttpStatusCode.OK, disabled.Raw);

        // Changing password using the old mfaJwt must issue a password-only JWT (no amr=mfa).
        var changed = await SendJwtAsync(mfaJwt, HttpMethod.Post, $"/api/v2/users/{_alice.Id}/password", new
        {
            currentPassword = Password,
            newPassword = "Updated-Password-456!"
        });
        changed.Status.ShouldBe(HttpStatusCode.OK, changed.Raw);
        var replacementJwt = changed.Data["accessToken"]!.GetValue<string>();
        var parsed = new System.IdentityModel.Tokens.Jwt.JwtSecurityTokenHandler().ReadJwtToken(replacementJwt);
        parsed.Claims.Where(c => c.Type == SquidClaimTypes.AuthMethod).Select(c => c.Value).ShouldNotContain(AuthMethodValues.Mfa);
        parsed.Claims.Any(c => c.Type == SquidClaimTypes.MfaFactor).ShouldBeFalse();
    }

    [Fact]
    public async Task UserEndpoints_ReportTwoFactorEnabledAcrossEnrollmentAndAdminReset()
    {
        // Before enrollment: both Alice and Bob report twoFactorEnabled=false across canonical list, legacy list, and /me.
        (await ReadUserTwoFactorEnabledFromCanonicalListAsync(_admin.Jwt, _alice.Id)).ShouldBeFalse();
        (await ReadUserTwoFactorEnabledFromLegacyListAsync(_admin.Jwt, _alice.Id)).ShouldBeFalse();
        (await SendJwtAsync(_alice.Jwt, HttpMethod.Get, "/api/v2/users/me")).Data["twoFactorEnabled"]!.GetValue<bool>().ShouldBeFalse();

        // Pending enrollment (started, not yet confirmed) must still report twoFactorEnabled=false.
        var aliceStart = await SendJwtAsync(_alice.Jwt, HttpMethod.Post, "/api/v2/users/me/mfa/enrollment/start", new { currentPassword = Password });
        aliceStart.Status.ShouldBe(HttpStatusCode.OK, aliceStart.Raw);
        var aliceSecret = aliceStart.Data["manualEntryKey"]!.GetValue<string>();

        (await ReadUserTwoFactorEnabledFromCanonicalListAsync(_admin.Jwt, _alice.Id)).ShouldBeFalse();
        (await SendJwtAsync(_alice.Jwt, HttpMethod.Get, "/api/v2/users/me")).Data["twoFactorEnabled"]!.GetValue<bool>().ShouldBeFalse();

        // After confirmation: Alice reports twoFactorEnabled=true everywhere while Bob remains false.
        var aliceConfirm = await SendJwtAsync(_alice.Jwt, HttpMethod.Post, "/api/v2/users/me/mfa/enrollment/confirm", new { code = ComputeTotp(aliceSecret) });
        aliceConfirm.Status.ShouldBe(HttpStatusCode.OK, aliceConfirm.Raw);
        aliceConfirm.Data["userAccount"]!["twoFactorEnabled"]!.GetValue<bool>().ShouldBeTrue();
        var aliceMfaJwt = aliceConfirm.Data["accessToken"]!.GetValue<string>();

        (await ReadUserTwoFactorEnabledFromCanonicalListAsync(_admin.Jwt, _alice.Id)).ShouldBeTrue();
        (await ReadUserTwoFactorEnabledFromLegacyListAsync(_admin.Jwt, _alice.Id)).ShouldBeTrue();
        (await ReadUserTwoFactorEnabledFromCanonicalListAsync(_admin.Jwt, _bob.Id)).ShouldBeFalse();
        (await SendJwtAsync(aliceMfaJwt, HttpMethod.Get, "/api/v2/users/me")).Data["twoFactorEnabled"]!.GetValue<bool>().ShouldBeTrue();

        // Admin enrolls and resets Alice's 2FA -> Alice immediately returns to twoFactorEnabled=false in user lists.
        var adminStart = await SendJwtAsync(_admin.Jwt, HttpMethod.Post, "/api/v2/users/me/mfa/enrollment/start", new { currentPassword = Password });
        adminStart.Status.ShouldBe(HttpStatusCode.OK, adminStart.Raw);
        var adminSecret = adminStart.Data["manualEntryKey"]!.GetValue<string>();
        var adminConfirm = await SendJwtAsync(_admin.Jwt, HttpMethod.Post, "/api/v2/users/me/mfa/enrollment/confirm", new { code = ComputeTotp(adminSecret) });
        adminConfirm.Status.ShouldBe(HttpStatusCode.OK, adminConfirm.Raw);
        var adminMfaJwt = adminConfirm.Data["accessToken"]!.GetValue<string>();

        AdvanceTimestep();
        var reset = await SendJwtAsync(adminMfaJwt, HttpMethod.Post, $"/api/v2/users/{_alice.Id}/mfa/reset", new
        {
            operatorVerificationCode = ComputeTotp(adminSecret)
        });
        reset.Status.ShouldBe(HttpStatusCode.OK, reset.Raw);

        (await ReadUserTwoFactorEnabledFromCanonicalListAsync(adminMfaJwt, _alice.Id)).ShouldBeFalse();
        (await ReadUserTwoFactorEnabledFromLegacyListAsync(adminMfaJwt, _alice.Id)).ShouldBeFalse();
        (await ReadUserTwoFactorEnabledFromCanonicalListAsync(adminMfaJwt, _admin.Id)).ShouldBeTrue();
    }

    [Fact]
    public async Task AuthenticationSettings_StaleExpectedPolicyVersion_Returns409AndPreservesLatestPolicy()
    {
        var (adminSecret, adminMfaJwt) = await EnrollAdminAndEnableGlobalTwoFactorAsync();

        var loaded = await SendJwtAsync(adminMfaJwt, HttpMethod.Get, "/api/v2/authentication-settings");
        loaded.Status.ShouldBe(HttpStatusCode.OK, loaded.Raw);
        var loadedVersion = loaded.Data["twoFactorPolicyVersion"]!.GetValue<long>();

        // First update succeeds and advances twoFactorPolicyVersion.
        AdvanceTimestep();
        var first = await SendJwtAsync(adminMfaJwt, HttpMethod.Put, "/api/v2/authentication-settings", new
        {
            requireTwoFactor = false,
            includedUserIds = new[] { _alice.Id },
            expectedPolicyVersion = loadedVersion,
            operatorVerificationCode = ComputeTotp(adminSecret)
        });
        first.Status.ShouldBe(HttpStatusCode.OK, first.Raw);
        var nextVersion = first.Data["twoFactorPolicyVersion"]!.GetValue<long>();
        nextVersion.ShouldBe(loadedVersion + 1);

        // Second update carrying the stale version fails with 409 AuthenticationSettingsConcurrentChange.
        AdvanceTimestep();
        var staleCode = ComputeTotp(adminSecret);
        var stale = await SendJwtAsync(adminMfaJwt, HttpMethod.Put, "/api/v2/authentication-settings", new
        {
            requireTwoFactor = false,
            includedUserIds = new[] { _bob.Id },
            expectedPolicyVersion = loadedVersion,
            operatorVerificationCode = staleCode
        });
        stale.Status.ShouldBe(HttpStatusCode.Conflict, stale.Raw);
        stale.ErrorKind.ShouldBe(AuthenticationSettingsConcurrentChangeException.ErrorKind);

        // Retrying with the latest version succeeds with the same TOTP code (not consumed by the 409 pre-check).
        var retried = await SendJwtAsync(adminMfaJwt, HttpMethod.Put, "/api/v2/authentication-settings", new
        {
            requireTwoFactor = false,
            includedUserIds = new[] { _alice.Id, _bob.Id },
            expectedPolicyVersion = nextVersion,
            operatorVerificationCode = staleCode
        });
        retried.Status.ShouldBe(HttpStatusCode.OK, retried.Raw);
        retried.Data["includedUserIds"]!.AsArray().Select(n => n!.GetValue<int>()).ShouldBe(new[] { _alice.Id, _bob.Id }.OrderBy(id => id));
    }

    private async Task<bool> ReadUserTwoFactorEnabledFromCanonicalListAsync(string jwt, int userId)
    {
        var response = await SendJwtAsync(jwt, HttpMethod.Get, "/api/v2/users?take=500");
        response.Status.ShouldBe(HttpStatusCode.OK, response.Raw);

        var user = response.Data["items"]!.AsArray().Single(u => u!["id"]!.GetValue<int>() == userId);
        return user!["twoFactorEnabled"]!.GetValue<bool>();
    }

    private async Task<bool> ReadUserTwoFactorEnabledFromLegacyListAsync(string jwt, int userId)
    {
        var response = await SendJwtAsync(jwt, HttpMethod.Get, "/api/users/list");
        response.Status.ShouldBe(HttpStatusCode.OK, response.Raw);

        var user = response.Data.AsArray().Single(u => u!["id"]!.GetValue<int>() == userId);
        return user!["twoFactorEnabled"]!.GetValue<bool>();
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static void FailRateLimitReset(ContainerBuilder builder, Exception failure)
    {
        var limiter = Substitute.For<IMfaRateLimiter>();
        limiter.ReleaseSuccessAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(Task.FromException(failure));
        builder.RegisterInstance(limiter).As<IMfaRateLimiter>();
    }

    private void AdvanceTimestep() => _fixture.Clock.Advance(TimeSpan.FromSeconds(35));

    private string ComputeTotp(string base32Secret, int stepOffset = 0)
    {
        TotpFactorProvider.TryBase32Decode(base32Secret, out var secretBytes).ShouldBeTrue();
        var step = TotpFactorProvider.GetTimestep(_fixture.Clock.GetUtcNow()) + stepOffset;
        return TotpFactorProvider.ComputeCode(secretBytes, step);
    }

    private string ComputeWrongTotp(string base32Secret)
    {
        var validWindow = new HashSet<string>(StringComparer.Ordinal)
        {
            ComputeTotp(base32Secret, -1),
            ComputeTotp(base32Secret, 0),
            ComputeTotp(base32Secret, 1)
        };

        foreach (var candidate in new[] { "000000", "111111", "222222", "333333" })
        {
            if (!validWindow.Contains(candidate))
                return candidate;
        }

        return "999999";
    }

    private async Task<(string AdminSecret, string AdminMfaJwt)> EnrollAdminAndEnableGlobalTwoFactorAsync()
    {
        var start = await SendJwtAsync(_admin.Jwt, HttpMethod.Post, "/api/v2/users/me/mfa/enrollment/start", new { currentPassword = Password });
        start.Status.ShouldBe(HttpStatusCode.OK, start.Raw);
        var adminSecret = start.Data["manualEntryKey"]!.GetValue<string>();

        var confirm = await SendJwtAsync(_admin.Jwt, HttpMethod.Post, "/api/v2/users/me/mfa/enrollment/confirm", new
        {
            code = ComputeTotp(adminSecret)
        });
        confirm.Status.ShouldBe(HttpStatusCode.OK, confirm.Raw);
        var adminMfaJwt = confirm.Data["accessToken"]!.GetValue<string>();

        AdvanceTimestep();
        var enable = await SendJwtAsync(adminMfaJwt, HttpMethod.Put, "/api/v2/authentication-settings", new
        {
            requireTwoFactor = true,
            operatorVerificationCode = ComputeTotp(adminSecret)
        });
        enable.Status.ShouldBe(HttpStatusCode.OK, enable.Raw);

        return (adminSecret, adminMfaJwt);
    }

    private async Task<(string Secret, string AccessToken, List<string> RecoveryCodes)> CompleteChallengeEnrollmentAsync(string challengeToken)
    {
        var start = await SendAnonymousAsync(HttpMethod.Post, "/api/v2/mfa-challenges/enrollment/start", new
        {
            challengeToken,
            factorType = MfaFactorTypes.Totp
        });
        start.Status.ShouldBe(HttpStatusCode.OK, start.Raw);
        var secret = start.Data["manualEntryKey"]!.GetValue<string>();

        var confirm = await SendAnonymousAsync(HttpMethod.Post, "/api/v2/mfa-challenges/enrollment/confirm", new
        {
            challengeToken,
            code = ComputeTotp(secret)
        });
        confirm.Status.ShouldBe(HttpStatusCode.OK, confirm.Raw);

        return (
            secret,
            confirm.Data["accessToken"]!.GetValue<string>(),
            ReadStringList(confirm.Data["recoveryCodes"])
        );
    }

    private async Task<string> CreateMyApiKeyAsync(string jwt, string purpose)
    {
        var response = await SendJwtAsync(jwt, HttpMethod.Post, "/api/v2/users/me/api-keys", new { purpose });
        response.Status.ShouldBe(HttpStatusCode.OK, response.Raw);
        return response.Data["apiKey"]!.GetValue<string>();
    }

    private Task<ApiAnswer> LoginHttpAsync(string userName, string password) =>
        SendAnonymousAsync(HttpMethod.Post, "/auth/login", new { userName, password });

    private Task<ApiAnswer> SendAnonymousAsync(HttpMethod method, string path, object body = null) =>
        SendCoreAsync(_ => { }, method, path, body);

    private Task<ApiAnswer> SendJwtAsync(string jwt, HttpMethod method, string path, object body = null) =>
        SendCoreAsync(r => r.Headers.Authorization = new AuthenticationHeaderValue("Bearer", jwt), method, path, body);

    private Task<ApiAnswer> SendApiKeyAsync(string apiKey, HttpMethod method, string path, object body = null) =>
        SendCoreAsync(r => r.Headers.Add(ApiKeyHeader, apiKey), method, path, body);

    private async Task<ApiAnswer> SendCoreAsync(Action<HttpRequestMessage> authenticate, HttpMethod method, string path, object body)
    {
        using var request = new HttpRequestMessage(method, path);

        authenticate(request);
        request.Headers.Add("X-Space-Id", SpaceId.ToString());

        if (body != null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        return new ApiAnswer(response.StatusCode, raw, string.IsNullOrWhiteSpace(raw) ? null : JsonNode.Parse(raw));
    }

    private static List<string> ReadStringList(JsonNode node) =>
        node!.AsArray().Select(item => item!.GetValue<string>()).ToList();

    private async Task<TestCaller> CreatePersonAsync(string prefix)
    {
        var userName = $"{prefix}-{Guid.NewGuid():N}";
        var created = await _fixture.CreateUserAsync(userName, Password);
        var login = await _fixture.LoginAsync(userName, Password);

        return new TestCaller(created.UserAccount.Id, userName, login.AccessToken);
    }

    private async Task<TestCaller> CreateAdministratorAsync()
    {
        var person = await CreatePersonAsync("admin");

        await _fixture.Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>(
            (teams, roles, scopedRoles) => GrantAdministratorAsync(teams, roles, scopedRoles, person.Id));

        return person;
    }

    private static async Task GrantAdministratorAsync(ITeamDataProvider teams, IUserRoleDataProvider roles, IScopedUserRoleDataProvider scopedRoles, int userId)
    {
        var team = new Team { Name = $"administrators-{userId}", SpaceId = SpaceId };

        await teams.AddAsync(team);
        await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = userId });

        await scopedRoles.AddAsync(new ScopedUserRole
        {
            TeamId = team.Id,
            UserRoleId = (await EnsureRoleAsync(roles, BuiltInRoles.SystemAdministrator)).Id,
            SpaceId = null
        });
        await scopedRoles.AddAsync(new ScopedUserRole
        {
            TeamId = team.Id,
            UserRoleId = (await EnsureRoleAsync(roles, BuiltInRoles.SpaceOwner)).Id,
            SpaceId = SpaceId
        });
    }

    private static async Task<UserRole> EnsureRoleAsync(IUserRoleDataProvider roles, BuiltInRoleDefinition definition)
    {
        var existing = await roles.GetByNameAsync(definition.Name);
        if (existing != null) return existing;

        var role = new UserRole { Name = definition.Name, Description = definition.Description, IsBuiltIn = true };
        await roles.AddAsync(role);
        await roles.SetPermissionsAsync(role.Id, definition.Permissions.Select(p => p.ToString()).ToList());

        return role;
    }

    private sealed record TestCaller(int Id, string UserName, string Jwt);

    private sealed record ApiAnswer(HttpStatusCode Status, string Raw, JsonNode Body)
    {
        public JsonNode Data => Body?["data"];

        public string ErrorKind => Body?["errorKind"]?.GetValue<string>();
    }
}

/// <summary>
/// Separate isolated E2E host configured WITHOUT <c>Security:VariableEncryption:MasterKey</c>
/// to verify that two-factor enrollment and enabling instance-wide 2FA fail closed with HTTP 409 <c>MfaMasterKeyRequired</c>.
/// </summary>
[Trait("Category", "E2E")]
public class MfaMissingMasterKeyE2ETests : IClassFixture<MissingMasterKeyApiHostE2EFixture>, IAsyncLifetime
{
    private const int SpaceId = 1;
    private const string Password = "Password123!";

    private readonly MissingMasterKeyApiHostE2EFixture _fixture;
    private string _adminJwt;

    public MfaMissingMasterKeyE2ETests(MissingMasterKeyApiHostE2EFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        var userName = $"admin-nomk-{Guid.NewGuid():N}";
        var created = await _fixture.CreateUserAsync(userName, Password);
        var login = await _fixture.LoginAsync(userName, Password);
        _adminJwt = login.AccessToken;

        await _fixture.Run<ITeamDataProvider, IUserRoleDataProvider, IScopedUserRoleDataProvider>(async (teams, roles, scopedRoles) =>
        {
            var team = new Team { Name = $"administrators-{created.UserAccount.Id}", SpaceId = SpaceId };
            await teams.AddAsync(team);
            await teams.AddMemberAsync(new TeamMember { TeamId = team.Id, UserId = created.UserAccount.Id });

            var sysAdmin = await roles.GetByNameAsync(BuiltInRoles.SystemAdministrator.Name);
            if (sysAdmin == null)
            {
                sysAdmin = new UserRole
                {
                    Name = BuiltInRoles.SystemAdministrator.Name,
                    Description = BuiltInRoles.SystemAdministrator.Description,
                    IsBuiltIn = true
                };
                await roles.AddAsync(sysAdmin);
                await roles.SetPermissionsAsync(sysAdmin.Id, BuiltInRoles.SystemAdministrator.Permissions.Select(p => p.ToString()).ToList());
            }

            await scopedRoles.AddAsync(new ScopedUserRole
            {
                TeamId = team.Id,
                UserRoleId = sysAdmin.Id,
                SpaceId = null
            });
        });
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task MasterKeyMissing_FailsClosed_OnEnrollmentAndEnablingGlobalPolicy()
    {
        var settings = await SendJwtAsync(HttpMethod.Get, "/api/v2/authentication-settings");
        settings.Status.ShouldBe(HttpStatusCode.OK, settings.Raw);
        settings.Body["data"]!["masterKeyReady"]!.GetValue<bool>().ShouldBeFalse();
        settings.Body["data"]!["requireTwoFactor"]!.GetValue<bool>().ShouldBeFalse();

        var startEnrollment = await SendJwtAsync(HttpMethod.Post, "/api/v2/users/me/mfa/enrollment/start", new { currentPassword = Password });
        startEnrollment.Status.ShouldBe(HttpStatusCode.Conflict, startEnrollment.Raw);
        startEnrollment.Body["errorKind"]!.GetValue<string>().ShouldBe(MfaMasterKeyRequiredException.ErrorKind);

        var enablePolicy = await SendJwtAsync(HttpMethod.Put, "/api/v2/authentication-settings", new
        {
            requireTwoFactor = true,
            operatorVerificationCode = "123456"
        });
        enablePolicy.Status.ShouldBe(HttpStatusCode.Conflict, enablePolicy.Raw);
        enablePolicy.Body["errorKind"]!.GetValue<string>().ShouldBe(MfaMasterKeyRequiredException.ErrorKind);

        var afterSettings = await SendJwtAsync(HttpMethod.Get, "/api/v2/authentication-settings");
        afterSettings.Status.ShouldBe(HttpStatusCode.OK, afterSettings.Raw);
        afterSettings.Body["data"]!["requireTwoFactor"]!.GetValue<bool>().ShouldBeFalse();
        afterSettings.Body["data"]!["twoFactorPolicyVersion"]!.GetValue<long>().ShouldBe(0);
    }

    private async Task<(HttpStatusCode Status, string Raw, JsonNode Body)> SendJwtAsync(HttpMethod method, string path, object body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _adminJwt);
        request.Headers.Add("X-Space-Id", SpaceId.ToString());

        if (body != null)
            request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

        using var response = await _fixture.Client.SendAsync(request);
        var raw = await response.Content.ReadAsStringAsync();

        return (response.StatusCode, raw, string.IsNullOrWhiteSpace(raw) ? null : JsonNode.Parse(raw));
    }
}

public sealed class TwoFactorApiHostE2EFixture : ApiHostE2EFixture<TwoFactorAuthenticationE2ETests>
{
    public const string AllowedOrigin = "https://mfa-ui.example.test";
    private static readonly string StrongMasterKey =
        Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)i).ToArray());

    public AdvanceableTimeProvider Clock { get; } = new(DateTimeOffset.UtcNow);

    protected override void RegisterOverrides(ContainerBuilder builder, IConfiguration configuration)
    {
        base.RegisterOverrides(builder, configuration);

        configuration["Security:VariableEncryption:MasterKey"] = StrongMasterKey;
        builder.RegisterInstance<TimeProvider>(Clock).SingleInstance();
    }

    protected override void ConfigureAppConfiguration(IConfigurationBuilder configuration)
    {
        base.ConfigureAppConfiguration(configuration);

        configuration.AddInMemoryCollection(new Dictionary<string, string>
        {
            ["Security:VariableEncryption:MasterKey"] = StrongMasterKey,
            ["AllowableCorsOrigins"] = AllowedOrigin
        });
    }

    protected override void ConfigureTestServices(IServiceCollection services)
    {
        base.ConfigureTestServices(services);

        services.AddSingleton<TimeProvider>(Clock);
    }
}

public sealed class MissingMasterKeyApiHostE2EFixture : ApiHostE2EFixture<MfaMissingMasterKeyE2ETests>
{
    protected override void RegisterOverrides(ContainerBuilder builder, IConfiguration configuration)
    {
        base.RegisterOverrides(builder, configuration);

        configuration["Security:VariableEncryption:MasterKey"] = string.Empty;
    }

    protected override void ConfigureAppConfiguration(IConfigurationBuilder configuration)
    {
        base.ConfigureAppConfiguration(configuration);

        configuration.AddInMemoryCollection(new Dictionary<string, string>
        {
            ["Security:VariableEncryption:MasterKey"] = string.Empty
        });
    }
}

public sealed class AdvanceableTimeProvider(DateTimeOffset startUtc) : TimeProvider
{
    private long _utcTicks = startUtc.UtcTicks;

    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

    public void Advance(TimeSpan delta) => Interlocked.Add(ref _utcTicks, delta.Ticks);
}
