using System.IdentityModel.Tokens.Jwt;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Moq;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Account;
using Squid.Core.Services.Account.Exceptions;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.Authentication.TwoFactor;
using Squid.Core.Services.Caching;
using Squid.Message.Commands.Account;
using Squid.Message.Constants;
using Squid.Message.Requests.Account;

namespace Squid.IntegrationTests.Services.Account;

/// <summary>
/// The check behind every signed-in request, resolved from the real container and asked against real Postgres about real sign-in tokens: what
/// ends one, what does not, two writers of one account at once, and the <c>sign_in_version</c> migration on existing users. Redis is replaced by
/// an in-memory <see cref="ICacheManager"/>.
/// </summary>
public class UserSessionValidatorIntegrationTests : IntegrationTestBase<UserSessionValidatorIntegrationTests>
{
    private const string MigrationScript = "20261224_add_user_account_sign_in_version.sql";
    private const string Password = "123456";
    private const int Missing = 987654;

    public UserSessionValidatorIntegrationTests() : base("UserSessions", "squid_it_user_sessions", RegisterFakes)
    {
    }

    public enum Change { TheirOwn, Reset, Disabling, SigningIn }

    [Theory]
    [InlineData(Change.TheirOwn)]
    [InlineData(Change.Reset)]
    [InlineData(Change.Disabling)]
    public async Task AChange_EndsTheSignInsMadeBeforeIt_FromTheNextQuestionOn(Change change)
    {
        var alice = await AddUserAsync("alice");
        await AddUserAsync("bob");
        var before = await SignInAsync("alice");
        var somebodyElses = await SignInAsync("bob");

        (await IsActiveAsync(before)).ShouldBeTrue();

        await MakeAsync(change, alice);

        (await IsActiveAsync(before)).ShouldBeFalse();
        (await IsActiveAsync(somebodyElses)).ShouldBeTrue("nobody else's sign-in ends");
    }

    [Fact]
    public async Task EnablingADisabledAccountAgain_RevivesNoSignIn_ButTheNextOneIsActive()
    {
        var alice = await AddUserAsync("alice");
        var before = await SignInAsync("alice");

        await MakeAsync(Change.Disabling, alice);
        await Run<IAccountService>(accounts => accounts.UpdateUserStatusAsync(alice, isDisabled: false, currentUserId: CurrentUsers.InternalUser.Id));

        (await IsActiveAsync(before)).ShouldBeFalse();
        (await IsActiveAsync(await SignInAsync("alice"))).ShouldBeTrue();
    }

    [Fact]
    public async Task TheSignInTheirOwnChangeReturns_IsActive_UntilTheNextChange()
    {
        var alice = await AddUserAsync("alice");

        var first = await ChangeOwnPasswordAsync(alice);
        (await IsActiveAsync(first.AccessToken)).ShouldBeTrue();

        var second = await ChangeOwnPasswordAsync(alice);
        (await IsActiveAsync(first.AccessToken)).ShouldBeFalse();
        (await IsActiveAsync(second.AccessToken)).ShouldBeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelfPasswordChange_TokenIssuanceFails_RollsBackPasswordVersionAndChallenge(bool enrolled)
    {
        var userId = await AddUserAsync("alice");
        var before = await Run<IRepository, UserAccount>(repo => repo.GetByIdAsync<UserAccount>(userId).AsTask());
        var challenge = await Run<IMfaChallengeStore, IssuedMfaChallenge>(store =>
            store.CreateAsync(userId, enrolled ? MfaChallengePurposes.LoginVerify : MfaChallengePurposes.Enrollment));
        var failure = new InvalidOperationException("Replacement token issuance failed");
        var tokens = new Mock<IUserTokenService>(MockBehavior.Strict);
        VerifiedMfaSession verifiedMfa = null;
        if (enrolled)
        {
            var now = DateTimeOffset.UtcNow;
            await Run<IRepository, IUnitOfWork>(async (repo, uow) =>
            {
                await repo.InsertAsync(new UserAccountMfa { UserAccountId = userId, EnabledAt = now, UpdatedAt = now });
                await uow.SaveChangesAsync();
            });
            verifiedMfa = new VerifiedMfaSession(MfaFactorTypes.Totp, now);
            tokens.Setup(t => t.GenerateMfaToken(It.IsAny<UserAccount>(), verifiedMfa)).Throws(failure);
        }
        else
            tokens.Setup(t => t.GenerateToken(It.IsAny<UserAccount>())).Throws(failure);

        var error = await Should.ThrowAsync<InvalidOperationException>(() =>
            Run<IAccountService>(accounts => accounts.ChangePasswordAsync(userId, Password, "updated-password", isSelf: true, verifiedMfa),
                builder => builder.RegisterInstance(tokens.Object).As<IUserTokenService>()));

        error.ShouldBeSameAs(failure);
        await Run<IRepository>(async repo =>
        {
            var after = await repo.GetByIdAsync<UserAccount>(userId);
            after.SignInVersion.ShouldBe(before.SignInVersion);
            after.MustChangePassword.ShouldBe(before.MustChangePassword);
            string.Equals(after.PasswordHash, before.PasswordHash, StringComparison.Ordinal).ShouldBeTrue();
            (await repo.GetByIdAsync<MfaAuthChallenge>(challenge.ChallengeId)).ConsumedAt.ShouldBeNull();
        });
    }

    [Fact]
    public async Task AnAccountThatDoesNotExist_IsNotActive() => (await IsActiveAsync(Missing, signInVersion: 0)).ShouldBeFalse();

    // Two servers handle a request for the same account at once: this one read the account, then the other one reset the password.
    // Signing in changes the account as well when an older version stored its password, and must not bring that password back.
    [Theory]
    [InlineData(Change.TheirOwn)]
    [InlineData(Change.Disabling)]
    [InlineData(Change.SigningIn)]
    public async Task AChangeMadeFromAnAccountReadBeforeAReset_Fails_AndTheResetStands(Change change)
    {
        var alice = await AddUserAsync("alice");
        await StorePasswordAsAnOlderVersionDidAsync(alice);

        await Run<IRepository, IAccountService>(async (repository, accounts) =>
        {
            await repository.FirstOrDefaultAsync<UserAccount>(u => u.Id == alice);

            await Run<IAccountService>(otherServer => otherServer.ChangePasswordAsync(alice, null, "given-by-admin", isSelf: false));

            await Should.ThrowAsync<UserAccountConcurrentChangeException>(() => MakeAsync(change, alice, accounts));
        });

        (await SignInAsync("alice", "given-by-admin")).ShouldNotBeNullOrEmpty("the password the reset gave still works");
    }

    [Fact]
    public async Task Migration_OnADatabaseWithExistingUsers_SignsNobodyOut()
    {
        await ExecuteSqlAsync("ALTER TABLE user_account DROP COLUMN sign_in_version");
        await ExecuteSqlAsync("INSERT INTO user_account (id, user_name, normalized_user_name, display_name, password_hash, is_disabled, is_system, created_date, last_modified_date) VALUES (41, 'existing', 'EXISTING', 'Existing', 'unused', false, false, now(), now())");

        var script = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, DbUpRunner.ScriptFolder, MigrationScript));
        await ExecuteSqlAsync(script);
        await ExecuteSqlAsync(script);

        (await IsActiveAsync(41, signInVersion: 0)).ShouldBeTrue("a sign-in from before the upgrade carries no version, which counts as 0");
        (await ScalarAsync<string>("SELECT is_nullable FROM information_schema.columns WHERE table_name = 'user_account' AND column_name = 'sign_in_version'")).ShouldBe("NO");
    }

    private Task MakeAsync(Change change, int userId) => Run<IAccountService>(accounts => MakeAsync(change, userId, accounts));

    private static Task MakeAsync(Change change, int userId, IAccountService accounts) => change switch
    {
        Change.TheirOwn => accounts.ChangePasswordAsync(userId, Password, Password, isSelf: true),
        Change.Reset => accounts.ChangePasswordAsync(userId, null, Password, isSelf: false),
        Change.SigningIn => accounts.LoginAsync(new LoginRequest { UserName = "alice", Password = Password }),
        _ => accounts.UpdateUserStatusAsync(userId, isDisabled: true, currentUserId: CurrentUsers.InternalUser.Id)
    };

    private Task<ChangePasswordResponseData> ChangeOwnPasswordAsync(int userId) => Run<IAccountService, ChangePasswordResponseData>(accounts => accounts.ChangePasswordAsync(userId, Password, Password, isSelf: true));

    private async Task<int> AddUserAsync(string userName) => (await Run<IAccountService, CreateUserResponseData>(accounts => accounts.CreateUserAsync(new CreateUserCommand { UserName = userName, Password = Password }))).UserAccount.Id;

    private async Task<string> SignInAsync(string userName, string password = Password) => (await Run<IAccountService, LoginResponseData>(accounts => accounts.LoginAsync(new LoginRequest { UserName = userName, Password = password }))).AccessToken;

    /// <summary>Asks about a sign-in the way a request carrying it does: by the account and the version its token names.</summary>
    private Task<bool> IsActiveAsync(string accessToken)
    {
        var claims = new JwtSecurityTokenHandler().ReadJwtToken(accessToken).Claims.ToDictionary(c => c.Type, c => c.Value);

        return IsActiveAsync(int.Parse(claims[System.Security.Claims.ClaimTypes.NameIdentifier]), int.Parse(claims[SquidClaimTypes.SignInVersion]));
    }

    private Task<bool> IsActiveAsync(int userId, int signInVersion) => Run<IUserSessionValidator, bool>(sessions => sessions.IsActiveAsync(userId, signInVersion));

    /// <summary>Stores a hash made with fewer rounds than today's, so the next sign-in stores the password again.</summary>
    private Task StorePasswordAsAnOlderVersionDidAsync(int userId)
    {
        var hash = new PasswordHasher<UserAccount>(Options.Create(new PasswordHasherOptions { IterationCount = 1000 })).HashPassword(null, Password);

        return ExecuteSqlAsync($"UPDATE user_account SET password_hash = '{hash}' WHERE id = {userId}");
    }

    private Task ExecuteSqlAsync(string sql) => Run<SquidDbContext>(context => context.Database.ExecuteSqlRawAsync(sql));

    private Task<T> ScalarAsync<T>(string sql) => Run<SquidDbContext, T>(async context => (await context.Database.SqlQueryRaw<T>(sql).ToListAsync()).Single());

    private static void RegisterFakes(ContainerBuilder builder)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = "squid-integration-user-sessions-key" }).Build();

        builder.RegisterInstance(new UserTokenService(configuration)).As<IUserTokenService>();
        builder.RegisterInstance(new MfaRateLimitKeyProvider(configuration)).As<IMfaRateLimitKeyProvider>();
        builder.RegisterInstance(new RecordingCacheManager()).As<ICacheManager>();
    }
}
