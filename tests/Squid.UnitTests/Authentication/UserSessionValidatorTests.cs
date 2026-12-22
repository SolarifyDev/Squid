using System.Linq;
using System.Linq.Expressions;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Authentication;

namespace Squid.UnitTests.Authentication;

public class UserSessionValidatorTests
{
    private readonly List<UserAccount> _users = [new() { Id = 5, UserName = "alice" }, new() { Id = 6, UserName = "off", IsDisabled = true }];

    [Theory]
    [InlineData(5, true)]
    [InlineData(6, false)]     // disabled
    [InlineData(999, false)]   // no such account
    public async Task OnlyAnExistingAccountThatIsNotDisabled_IsActive(int userId, bool expected)
    {
        var repository = new Mock<IRepository>();

        repository.Setup(r => r.QueryNoTracking(It.IsAny<Expression<Func<UserAccount, bool>>>())).Returns((Expression<Func<UserAccount, bool>> predicate) => _users.AsQueryable().Where(predicate).BuildMock());

        (await new UserSessionValidator(repository.Object).IsActiveAsync(userId, CancellationToken.None)).ShouldBe(expected);
    }
}
