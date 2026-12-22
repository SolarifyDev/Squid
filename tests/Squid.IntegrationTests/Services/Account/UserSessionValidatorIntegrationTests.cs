using Moq;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Account;
using Squid.Core.Services.Authentication;
using Squid.Core.Services.Caching;
using Squid.Message.Constants;

namespace Squid.IntegrationTests.Services.Account;

/// <summary>The account check behind every signed-in request, resolved from the real container and asked against real Postgres. Redis is replaced by an in-memory <see cref="ICacheManager"/>.</summary>
public class UserSessionValidatorIntegrationTests : IntegrationTestBase<UserSessionValidatorIntegrationTests>
{
    private const int Missing = 987654;

    public UserSessionValidatorIntegrationTests() : base("UserSessions", "squid_it_user_sessions", RegisterFakes)
    {
    }

    [Fact]
    public async Task TheAnswerFollowsTheAccount_FromTheNextQuestionOn()
    {
        var userId = await AddUserAsync();

        (await IsActiveAsync(userId)).ShouldBeTrue();

        await Run<IAccountService>(accounts => accounts.UpdateUserStatusAsync(userId, isDisabled: true, currentUserId: CurrentUsers.InternalUser.Id));
        (await IsActiveAsync(userId)).ShouldBeFalse();

        await Run<IAccountService>(accounts => accounts.UpdateUserStatusAsync(userId, isDisabled: false, currentUserId: CurrentUsers.InternalUser.Id));
        (await IsActiveAsync(userId)).ShouldBeTrue();
    }

    [Fact]
    public async Task AnAccountThatDoesNotExist_IsNotActive() => (await IsActiveAsync(Missing)).ShouldBeFalse();

    private Task<bool> IsActiveAsync(int userId) => Run<IUserSessionValidator, bool>(sessions => sessions.IsActiveAsync(userId));

    private async Task<int> AddUserAsync()
    {
        var user = new UserAccount { UserName = "alice", NormalizedUserName = "ALICE", DisplayName = "Alice", PasswordHash = "unused" };

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(user).ConfigureAwait(false);
            await unitOfWork.SaveChangesAsync().ConfigureAwait(false);
        });

        return user.Id;
    }

    private static void RegisterFakes(ContainerBuilder builder)
    {
        builder.RegisterInstance(Mock.Of<IUserTokenService>()).As<IUserTokenService>();
        builder.RegisterInstance(new RecordingCacheManager()).As<ICacheManager>();
    }
}
