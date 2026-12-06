using System.Linq;
using System.Linq.Expressions;
using Mediator.Net.Contracts;
using Squid.Core.Middlewares.Authorization;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Services.Account;
using Squid.Core.Services.Account.ApiKeys;
using Squid.Core.Services.Account.ApiKeys.Exceptions;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Identity;
using Squid.Message.Commands.Account;
using Squid.Message.Enums;
using Squid.Message.Enums.Account;
using Squid.Message.Models.Authorization;
using Squid.Message.Requests.Account;

namespace Squid.UnitTests.Services.Account.ApiKeys;

/// <summary>
/// "The caller acts on their own keys, or holds the permission" — the whole rule, through the two places that enforce it: the mediator's
/// authorization pipe (the permission each message declares <c>UnlessSelf</c>) and the management service (a key is never created for another person).
/// </summary>
public class ApiKeyAccessDecisionTableTests
{
    private const int CallerId = 10;
    private const int OtherPersonId = 20;
    private const int OtherServiceAccountId = 30;
    private const int KeyId = 99;

    public enum Target { Me, SelfById, OtherPerson, OtherServiceAccount }

    public enum Operation { List, Create, Delete }

    public enum Holds { Nothing, UserView, UserEdit, Administrator }

    [Theory]
    [InlineData(Target.Me, Operation.List, Holds.Nothing, true)]
    [InlineData(Target.Me, Operation.List, Holds.UserView, true)]
    [InlineData(Target.Me, Operation.List, Holds.UserEdit, true)]
    [InlineData(Target.Me, Operation.List, Holds.Administrator, true)]
    [InlineData(Target.Me, Operation.Create, Holds.Nothing, true)]
    [InlineData(Target.Me, Operation.Create, Holds.UserView, true)]
    [InlineData(Target.Me, Operation.Create, Holds.UserEdit, true)]
    [InlineData(Target.Me, Operation.Create, Holds.Administrator, true)]
    [InlineData(Target.Me, Operation.Delete, Holds.Nothing, true)]
    [InlineData(Target.Me, Operation.Delete, Holds.UserView, true)]
    [InlineData(Target.Me, Operation.Delete, Holds.UserEdit, true)]
    [InlineData(Target.Me, Operation.Delete, Holds.Administrator, true)]
    [InlineData(Target.SelfById, Operation.List, Holds.Nothing, true)]
    [InlineData(Target.SelfById, Operation.List, Holds.UserView, true)]
    [InlineData(Target.SelfById, Operation.List, Holds.UserEdit, true)]
    [InlineData(Target.SelfById, Operation.List, Holds.Administrator, true)]
    [InlineData(Target.SelfById, Operation.Create, Holds.Nothing, true)]
    [InlineData(Target.SelfById, Operation.Create, Holds.UserView, true)]
    [InlineData(Target.SelfById, Operation.Create, Holds.UserEdit, true)]
    [InlineData(Target.SelfById, Operation.Create, Holds.Administrator, true)]
    [InlineData(Target.SelfById, Operation.Delete, Holds.Nothing, true)]
    [InlineData(Target.SelfById, Operation.Delete, Holds.UserView, true)]
    [InlineData(Target.SelfById, Operation.Delete, Holds.UserEdit, true)]
    [InlineData(Target.SelfById, Operation.Delete, Holds.Administrator, true)]
    [InlineData(Target.OtherPerson, Operation.List, Holds.Nothing, false)]
    [InlineData(Target.OtherPerson, Operation.List, Holds.UserView, true)]
    [InlineData(Target.OtherPerson, Operation.List, Holds.UserEdit, false)]
    [InlineData(Target.OtherPerson, Operation.List, Holds.Administrator, true)]
    [InlineData(Target.OtherPerson, Operation.Create, Holds.Nothing, false)]
    [InlineData(Target.OtherPerson, Operation.Create, Holds.UserView, false)]
    [InlineData(Target.OtherPerson, Operation.Create, Holds.UserEdit, false)]       // a key for another person would let the creator act as them
    [InlineData(Target.OtherPerson, Operation.Create, Holds.Administrator, false)]  // not even an administrator
    [InlineData(Target.OtherPerson, Operation.Delete, Holds.Nothing, false)]
    [InlineData(Target.OtherPerson, Operation.Delete, Holds.UserView, false)]
    [InlineData(Target.OtherPerson, Operation.Delete, Holds.UserEdit, true)]
    [InlineData(Target.OtherPerson, Operation.Delete, Holds.Administrator, true)]
    [InlineData(Target.OtherServiceAccount, Operation.List, Holds.Nothing, false)]
    [InlineData(Target.OtherServiceAccount, Operation.List, Holds.UserView, true)]
    [InlineData(Target.OtherServiceAccount, Operation.List, Holds.UserEdit, false)]
    [InlineData(Target.OtherServiceAccount, Operation.List, Holds.Administrator, true)]
    [InlineData(Target.OtherServiceAccount, Operation.Create, Holds.Nothing, false)]
    [InlineData(Target.OtherServiceAccount, Operation.Create, Holds.UserView, false)]
    [InlineData(Target.OtherServiceAccount, Operation.Create, Holds.UserEdit, true)]
    [InlineData(Target.OtherServiceAccount, Operation.Create, Holds.Administrator, true)]
    [InlineData(Target.OtherServiceAccount, Operation.Delete, Holds.Nothing, false)]
    [InlineData(Target.OtherServiceAccount, Operation.Delete, Holds.UserView, false)]
    [InlineData(Target.OtherServiceAccount, Operation.Delete, Holds.UserEdit, true)]
    [InlineData(Target.OtherServiceAccount, Operation.Delete, Holds.Administrator, true)]
    public async Task CallerActsOnOwnKeys_OrHoldsThePermission(Target target, Operation operation, Holds holds, bool expectedAllowed)
    {
        var message = BuildMessage(operation, UserIdOf(target));

        var allowed = await IsAllowedAsync(message, holds);

        allowed.ShouldBe(expectedAllowed, $"{operation} on {target}'s keys while holding {holds}");
    }

    // ── The two enforcement points, run as production runs them ──────────────

    private static async Task<bool> IsAllowedAsync(IMessage message, Holds holds)
    {
        try
        {
            await AuthorizeAsync(message, holds);
            await HandleAsync(message);

            return true;
        }
        catch (Exception ex) when (ex is PermissionDeniedException or ApiKeyForAnotherPersonException)
        {
            return false;
        }
    }

    private static async Task AuthorizeAsync(IMessage message, Holds holds)
    {
        var currentUser = new Mock<ICurrentUser>();
        currentUser.Setup(u => u.Id).Returns(CallerId);

        var context = new Mock<IContext<IMessage>>();
        context.Setup(c => c.Message).Returns(message);

        await new AuthorizationSpecification<IContext<IMessage>>(AuthorizationFor(holds), currentUser.Object, Mock.Of<IMessageScopeTargetResolver>(), Mock.Of<IResourceScopeContext>()).BeforeExecute(context.Object, CancellationToken.None);
    }

    private static IAuthorizationService AuthorizationFor(Holds holds)
    {
        var authorization = new Mock<IAuthorizationService>();

        authorization.Setup(a => a.AuthorizeAsync(It.IsAny<MessageAuthorizationRequest>(), It.IsAny<CancellationToken>())).Returns((MessageAuthorizationRequest request, CancellationToken _) => Authorize(holds, request));

        return authorization.Object;
    }

    private static Task<IReadOnlyList<PermissionGrants>> Authorize(Holds holds, MessageAuthorizationRequest request)
    {
        var denied = request.Permissions.FirstOrDefault(p => !Grants(holds, p), (Permission)(-1));

        if (denied != (Permission)(-1)) throw new PermissionDeniedException(denied, "not granted");

        return Task.FromResult<IReadOnlyList<PermissionGrants>>(request.Permissions.Select(p => new PermissionGrants(p, [RoleScopeGrant.Unrestricted])).ToList());
    }

    private static bool Grants(Holds holds, Permission permission) => holds switch
    {
        Holds.Administrator => true,
        Holds.UserView => permission == Permission.UserView,
        Holds.UserEdit => permission == Permission.UserEdit,
        _ => false
    };

    private static Task HandleAsync(IMessage message)
    {
        var service = BuildService();

        return message switch
        {
            ListUserApiKeysRequest list => service.ListForUserAsync(list.UserId ?? CallerId, list),
            CreateUserApiKeyCommand create => service.CreateForUserAsync(CallerId, create.UserId ?? CallerId, create),
            DeleteUserApiKeyCommand delete => service.RevokeForUserAsync(delete.UserId ?? CallerId, delete.Id),
            _ => throw new NotSupportedException(message.GetType().Name)
        };
    }

    private static ApiKeyManagementService BuildService()
    {
        var users = new List<UserAccount> { new() { Id = CallerId }, new() { Id = OtherPersonId }, new() { Id = OtherServiceAccountId, IsService = true } };
        var keys = users.Select(u => new UserAccountApiKey { Id = KeyId + u.Id, UserAccountId = u.Id, ApiKey = "sha256\nx", KeyHint = "API-ABCD", Kind = ApiKeyKind.User }).ToList();
        var repository = new Mock<IRepository>();
        var accountService = new Mock<IAccountService>();

        repository.Setup(r => r.QueryNoTracking(It.IsAny<Expression<Func<UserAccount, bool>>>())).Returns((Expression<Func<UserAccount, bool>> p) => (p == null ? users.AsQueryable() : users.AsQueryable().Where(p)).BuildMock());
        repository.Setup(r => r.QueryNoTracking(It.IsAny<Expression<Func<UserAccountApiKey, bool>>>())).Returns((Expression<Func<UserAccountApiKey, bool>> p) => keys.AsQueryable().Where(p).BuildMock());
        accountService.Setup(a => a.CreateApiKeyAsync(It.IsAny<int>(), It.IsAny<CreateApiKeyCommand>(), It.IsAny<ApiKeyKind>(), It.IsAny<CancellationToken>())).ReturnsAsync((int userId, CreateApiKeyCommand _, ApiKeyKind _, CancellationToken _) => new CreateApiKeyResponseData { Id = KeyId + userId, ApiKey = "raw" });

        return new ApiKeyManagementService(repository.Object, accountService.Object, Mock.Of<ICallerOriginAccessor>());
    }

    private static IMessage BuildMessage(Operation operation, int? userId) => operation switch
    {
        Operation.List => new ListUserApiKeysRequest { UserId = userId },
        Operation.Create => new CreateUserApiKeyCommand { UserId = userId, Purpose = "ci" },
        Operation.Delete => new DeleteUserApiKeyCommand { UserId = userId, Id = KeyId + (userId ?? CallerId) },
        _ => throw new ArgumentOutOfRangeException(nameof(operation))
    };

    private static int? UserIdOf(Target target) => target switch
    {
        Target.Me => null,
        Target.SelfById => CallerId,
        Target.OtherPerson => OtherPersonId,
        Target.OtherServiceAccount => OtherServiceAccountId,
        _ => throw new ArgumentOutOfRangeException(nameof(target))
    };
}
