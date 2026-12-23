using System.Linq;
using System.Linq.Expressions;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authentication;

namespace Squid.UnitTests.Authentication;

public class UserSessionValidatorTests
{
    private readonly List<UserAccount> _users = [new() { Id = 5, UserName = "alice", SignInVersion = 2 }, new() { Id = 6, UserName = "off", SignInVersion = 2, IsDisabled = true }];

    [Theory]
    [InlineData(5, 2, true)]
    [InlineData(5, 1, false)]     // from before the last password change
    [InlineData(5, 0, false)]     // from before sign-ins carried a version
    [InlineData(5, 3, false)]     // a version the account does not have
    [InlineData(6, 2, false)]     // disabled
    [InlineData(999, 0, false)]   // no such account
    public async Task OnlyTheCurrentSignInsOfAnExistingAccountThatIsNotDisabled_AreActive(int userId, int signInVersion, bool expected)
    {
        var repository = new Mock<IRepository>();

        repository.Setup(r => r.QueryNoTracking(It.IsAny<Expression<Func<UserAccount, bool>>>())).Returns((Expression<Func<UserAccount, bool>> predicate) => _users.AsQueryable().Where(predicate).BuildMock());

        (await new UserSessionValidator(repository.Object).IsActiveAsync(userId, signInVersion, CancellationToken.None)).ShouldBe(expected);
    }
}
