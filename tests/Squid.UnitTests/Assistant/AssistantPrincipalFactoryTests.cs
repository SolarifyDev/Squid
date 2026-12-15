using System.Linq;
using System.Security.Claims;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Assistant.Identity;
using Squid.Core.Services.Assistant.Identity.Exceptions;
using Squid.Message.Constants;

namespace Squid.UnitTests.Assistant;

public class AssistantPrincipalFactoryTests
{
    private readonly List<UserAccount> _users =
    [
        new() { Id = 5, UserName = "alice", DisplayName = "Alice" },
        new() { Id = 6, UserName = "off", IsDisabled = true },
        new() { Id = 7, UserName = "svc", IsService = true },
        new() { Id = 8, UserName = "sys", IsSystem = true },
        new() { Id = CurrentUsers.InternalUser.Id, UserName = CurrentUsers.InternalUser.Name }
    ];

    [Fact]
    public async Task APerson_GetsAPrincipalOfTheAssistantType_NeverTheJwtSession()
    {
        var principal = await Factory().BuildAsync(5, CancellationToken.None);

        principal.Identity.AuthenticationType.ShouldBe(AuthenticationSchemeConstants.AssistantAuthenticationType);
        principal.Identity.AuthenticationType.ShouldNotBe(AuthenticationSchemeConstants.JwtSessionAuthenticationType);
        principal.Identity.IsAuthenticated.ShouldBeTrue();
        principal.FindFirst(ClaimTypes.NameIdentifier).Value.ShouldBe("5");
        principal.FindFirst(ClaimTypes.Name).Value.ShouldBe("alice");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task AnIdThatIsNotAUser_IsRefused(int id)
    {
        await Should.ThrowAsync<AssistantUserIdInvalidException>(() => Factory().BuildAsync(id, CancellationToken.None));
    }

    [Fact]
    public async Task ADeletedOrUnknownUser_IsRefused_NotTheInternalUser()
    {
        await Should.ThrowAsync<AssistantUserNotFoundException>(() => Factory().BuildAsync(999, CancellationToken.None));
    }

    [Fact]
    public async Task ADisabledUser_IsRefused()
    {
        await Should.ThrowAsync<AssistantUserDisabledException>(() => Factory().BuildAsync(6, CancellationToken.None));
    }

    [Theory]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(CurrentUsers.InternalUser.Id)]
    public async Task AServiceOrSystemAccount_TheInternalUserIncluded_IsRefused(int id)
    {
        await Should.ThrowAsync<AssistantUserNotAPersonException>(() => Factory().BuildAsync(id, CancellationToken.None));
    }

    private AssistantPrincipalFactory Factory()
    {
        var repository = new Mock<IRepository>();

        repository.Setup(r => r.QueryNoTracking<UserAccount>(It.IsAny<System.Linq.Expressions.Expression<Func<UserAccount, bool>>>())).Returns((System.Linq.Expressions.Expression<Func<UserAccount, bool>> predicate) => _users.AsQueryable().Where(predicate).BuildMock());

        return new AssistantPrincipalFactory(repository.Object);
    }
}
