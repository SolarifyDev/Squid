using System.Linq;
using System.Linq.Expressions;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Account;
using Squid.Core.Services.Account.ApiKeys;
using Squid.Core.Services.Account.ApiKeys.Exceptions;
using Squid.Core.Services.AiAgents;
using Squid.Message.Commands.Account;
using Squid.Message.Constants;
using Squid.Message.Enums.Account;
using Squid.Message.Enums.AiAgents;

namespace Squid.UnitTests.Services.Account.ApiKeys;

public class ApiKeyManagementServiceTests
{
    private const int AliceId = 1;
    private const int BobId = 2;

    private readonly List<UserAccount> _users = [new() { Id = AliceId, DisplayName = "Alice" }, new() { Id = BobId, DisplayName = "Bob" }, new() { Id = CurrentUsers.InternalUser.Id, IsSystem = true }];
    private readonly List<UserAccountApiKey> _keys = [];
    private readonly Mock<IAccountService> _accountService = new();
    private readonly Mock<ICallerOriginAccessor> _callerOrigin = new();
    private readonly ApiKeyManagementService _sut;

    public ApiKeyManagementServiceTests()
    {
        var repository = new Mock<IRepository>();

        repository.Setup(r => r.QueryNoTracking(It.IsAny<Expression<Func<UserAccount, bool>>>())).Returns((Expression<Func<UserAccount, bool>> p) => (p == null ? _users.AsQueryable() : _users.AsQueryable().Where(p)).BuildMock());
        repository.Setup(r => r.QueryNoTracking(It.IsAny<Expression<Func<UserAccountApiKey, bool>>>())).Returns((Expression<Func<UserAccountApiKey, bool>> p) => _keys.AsQueryable().Where(p).BuildMock());

        _callerOrigin.Setup(o => o.IsAiAgent).Returns(() => _callerOrigin.Object.Current != CallerOrigin.None);

        _sut = new ApiKeyManagementService(repository.Object, _accountService.Object, _callerOrigin.Object);
    }

    [Theory]
    [InlineData(CallerOrigin.None, null, ApiKeyKind.User)]
    [InlineData(CallerOrigin.None, ApiKeyKind.User, ApiKeyKind.User)]
    [InlineData(CallerOrigin.None, ApiKeyKind.AiAgent, ApiKeyKind.AiAgent)]
    [InlineData(CallerOrigin.AiAgentKey, null, ApiKeyKind.AiAgent)]
    [InlineData(CallerOrigin.AiAgentKey, ApiKeyKind.User, ApiKeyKind.AiAgent)]
    [InlineData(CallerOrigin.AiAgentKey, ApiKeyKind.AiAgent, ApiKeyKind.AiAgent)]
    [InlineData(CallerOrigin.Mcp, ApiKeyKind.User, ApiKeyKind.AiAgent)]
    [InlineData(CallerOrigin.Assistant, null, ApiKeyKind.AiAgent)]
    public async Task Create_KindIsTheRequestedOne_ButAnAiAgentCanOnlyMintAiAgentKeys(CallerOrigin origin, ApiKeyKind? requested, ApiKeyKind expected)
    {
        _callerOrigin.Setup(o => o.Current).Returns(origin);
        SetupCreatedKey(AliceId, expected);

        var created = await _sut.CreateForUserAsync(AliceId, AliceId, new CreateUserApiKeyCommand { Purpose = "ci", Kind = requested });

        created.Kind.ShouldBe(expected);
        _accountService.Verify(a => a.CreateApiKeyAsync(AliceId, It.IsAny<CreateApiKeyCommand>(), expected, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(CallerOrigin.None, ApiKeyKind.User)]
    [InlineData(CallerOrigin.AiAgentKey, ApiKeyKind.AiAgent)]
    [InlineData(CallerOrigin.Mcp, ApiKeyKind.AiAgent)]
    [InlineData(CallerOrigin.Assistant, ApiKeyKind.AiAgent)]
    public async Task CreateForCaller_TheLegacyCreate_AlsoCannotLaunderAnAiAgentIntoAnOrdinaryKey(CallerOrigin origin, ApiKeyKind expected)
    {
        _callerOrigin.Setup(o => o.Current).Returns(origin);
        _accountService.Setup(a => a.CreateApiKeyAsync(AliceId, It.IsAny<CreateApiKeyCommand>(), It.IsAny<ApiKeyKind>(), It.IsAny<CancellationToken>())).ReturnsAsync(new CreateApiKeyResponseData { Id = 7, ApiKey = "raw-value", Description = "ci" });

        await _sut.CreateForCallerAsync(AliceId, new CreateApiKeyCommand { Description = "ci" });

        _accountService.Verify(a => a.CreateApiKeyAsync(AliceId, It.IsAny<CreateApiKeyCommand>(), expected, It.IsAny<CancellationToken>()), Times.Once);
    }

    private void SetupCreatedKey(int ownerId, ApiKeyKind kind)
    {
        _accountService.Setup(a => a.CreateApiKeyAsync(ownerId, It.IsAny<CreateApiKeyCommand>(), kind, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            _keys.Add(new UserAccountApiKey { Id = 7, UserAccountId = ownerId, ApiKey = "sha256\nabc", KeyHint = "API-ABCD", Description = "ci", Kind = kind });
            return new CreateApiKeyResponseData { Id = 7, ApiKey = "raw-value", Description = "ci" };
        });
    }

    [Theory]
    [InlineData(AliceId, false, ApiKeyKind.User, BobId)]   // Bob's key through Alice's route
    [InlineData(AliceId, true, ApiKeyKind.User, AliceId)]  // already revoked
    [InlineData(AliceId, false, ApiKeyKind.User, 0)]       // no such key
    public async Task Revoke_AKeyThatIsNotTheRouteUsersActiveKey_IsNotFound_AndRevokesNothing(int routeUserId, bool disabled, ApiKeyKind kind, int ownerId)
    {
        if (ownerId != 0) _keys.Add(new UserAccountApiKey { Id = 7, UserAccountId = ownerId, IsDisabled = disabled, Kind = kind });

        await Should.ThrowAsync<ApiKeyNotFoundException>(() => _sut.RevokeForUserAsync(routeUserId, 7));

        _accountService.Verify(a => a.DeleteApiKeyAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Revoke_ABootstrapKey_IsRefused_AndRevokesNothing()
    {
        _keys.Add(new UserAccountApiKey { Id = 7, UserAccountId = CurrentUsers.InternalUser.Id, Kind = ApiKeyKind.Bootstrap });

        await Should.ThrowAsync<BootstrapApiKeyNotRevocableException>(() => _sut.RevokeForUserAsync(CurrentUsers.InternalUser.Id, 7));

        _accountService.Verify(a => a.DeleteApiKeyAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Revoke_TheRouteUsersKey_GoesThroughTheOneRevocationPath()
    {
        _keys.Add(new UserAccountApiKey { Id = 7, UserAccountId = AliceId, Kind = ApiKeyKind.User });

        await _sut.RevokeForUserAsync(AliceId, 7);

        _accountService.Verify(a => a.DeleteApiKeyAsync(7, AliceId, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Create_ForASystemUser_IsRefused_EvenForItself()
    {
        await Should.ThrowAsync<ApiKeyForSystemUserException>(() => _sut.CreateForUserAsync(CurrentUsers.InternalUser.Id, CurrentUsers.InternalUser.Id, new CreateUserApiKeyCommand { Purpose = "Tentacle install bootstrap (system-shared, rotate via admin endpoint)" }));

        _accountService.Verify(a => a.CreateApiKeyAsync(It.IsAny<int>(), It.IsAny<CreateApiKeyCommand>(), It.IsAny<ApiKeyKind>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ForAUserThatDoesNotExist_IsNotFound(bool create)
    {
        Func<Task> act = create ? () => _sut.CreateForUserAsync(AliceId, 404, new CreateUserApiKeyCommand { Purpose = "ci" }) : () => _sut.ListForUserAsync(404, new Squid.Message.Requests.Account.ListUserApiKeysRequest());

        await Should.ThrowAsync<ApiKeyOwnerNotFoundException>(act);
    }

    [Fact]
    public async Task Create_ReturnsTheStoredKeyAsListed_PlusTheRawKey()
    {
        var expiresAt = DateTimeOffset.UtcNow.AddDays(3);
        _accountService.Setup(a => a.CreateApiKeyAsync(AliceId, It.Is<CreateApiKeyCommand>(c => c.Description == "ci" && c.ExpiresInDays == 3), ApiKeyKind.User, It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            _keys.Add(new UserAccountApiKey { Id = 7, UserAccountId = AliceId, ApiKey = "sha256\nabc", KeyHint = "API-ABCD", Description = "ci", ExpiresAt = expiresAt });
            return new CreateApiKeyResponseData { Id = 7, ApiKey = "raw-value", Description = "ci" };
        });

        var created = await _sut.CreateForUserAsync(AliceId, AliceId, new CreateUserApiKeyCommand { Purpose = "ci", ExpiresInDays = 3 });

        created.ApiKey.ShouldBe("raw-value");
        created.Id.ShouldBe(7);
        created.Hint.ShouldBe("API-ABCD");
        created.Purpose.ShouldBe("ci");
        created.OwnerUserId.ShouldBe(AliceId);
        created.Kind.ShouldBe(ApiKeyKind.User);
        created.ExpiresAt.ShouldBe(expiresAt);
    }

    [Theory]
    [InlineData(AliceId, true)]                       // a person creating their own key, whatever they authenticated with
    [InlineData(CurrentUsers.InternalUser.Id, false)] // a system user: what a bootstrap-key holder authenticates as
    public async Task CreateForCaller_TheLegacySelfServiceCreate_RefusesOnlySystemUsers(int callerId, bool expectedCreated)
    {
        _accountService.Setup(a => a.CreateApiKeyAsync(callerId, It.IsAny<CreateApiKeyCommand>(), ApiKeyKind.User, It.IsAny<CancellationToken>())).ReturnsAsync(new CreateApiKeyResponseData { Id = 7, ApiKey = "raw-value", Description = "ci" });

        var outcome = await Record.ExceptionAsync(() => _sut.CreateForCallerAsync(callerId, new CreateApiKeyCommand { Description = "ci" }));

        if (expectedCreated) outcome.ShouldBeNull();
        else outcome.ShouldBeOfType<ApiKeyForSystemUserException>();
        _accountService.Verify(a => a.CreateApiKeyAsync(callerId, It.IsAny<CreateApiKeyCommand>(), ApiKeyKind.User, It.IsAny<CancellationToken>()), expectedCreated ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task ListForUser_PagesOnlyThatUsersActiveKeys_NewestFirst()
    {
        var t0 = new DateTimeOffset(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);
        _keys.AddRange([Key(1, AliceId, t0), Key(2, AliceId, t0.AddDays(1)), Key(3, AliceId, t0.AddDays(1)), Key(4, BobId, t0.AddDays(2)), Key(5, AliceId, t0.AddDays(3), disabled: true)]);

        var page = await _sut.ListForUserAsync(AliceId, new Squid.Message.Requests.Account.ListUserApiKeysRequest { Skip = 1, Take = 2 });

        page.TotalCount.ShouldBe(3);
        page.Items.Select(k => k.Id).ShouldBe([2, 1], "newest first, ties broken by the higher id first");
    }

    private static UserAccountApiKey Key(int id, int userId, DateTimeOffset created, bool disabled = false) => new() { Id = id, UserAccountId = userId, CreatedDate = created, IsDisabled = disabled, ApiKey = "sha256\nx", KeyHint = "API-XXXX" };
}
