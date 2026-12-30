using System.Linq;
using System.Reflection;
using Mediator.Net.Contracts;
using Squid.Core.Middlewares.Authorization;
using Squid.Message.Attributes;
using Squid.Message.Commands.Apps;
using Squid.Message.Contracts;
using Squid.Message.Enums;

namespace Squid.UnitTests.Middlewares;

/// <summary>
/// Guards the "self, or holds the permission" rule: a message about one user's resources (<see cref="IUserScoped"/>) that declared no
/// permission for the non-self case would let any caller act on anyone's resources by naming them, and an <c>UnlessSelf</c> declared where
/// the pipe cannot tell who the message is about would be meaningless. Both are caught here, for every message in the assembly.
/// </summary>
public class SelfOrPermissionGuardTests
{
    private const int CallerId = 10;

    private static readonly Type[] Messages = typeof(IUserScoped).Assembly.GetTypes().Where(t => t.IsClass && !t.IsAbstract && typeof(IMessage).IsAssignableFrom(t)).ToArray();

    [Fact]
    public void EveryUserScopedMessage_DeclaresThePermissionItNeedsForAnotherUser()
    {
        var unguarded = Messages.Where(t => typeof(IUserScoped).IsAssignableFrom(t)).Where(t => !Attributes(t).Any(a => a.UnlessSelf)).Select(t => t.Name).ToList();

        unguarded.ShouldBeEmpty("declare [RequiresPermission(<permission>, UnlessSelf = true)] so acting on another user's resources needs a permission");
    }

    [Fact]
    public void UnlessSelf_IsOnlyDeclaredOnUserScopedMessages()
    {
        var misplaced = Messages.Where(t => Attributes(t).Any(a => a.UnlessSelf) && !typeof(IUserScoped).IsAssignableFrom(t)).Select(t => t.Name).ToList();

        misplaced.ShouldBeEmpty("UnlessSelf only means something on a message implementing IUserScoped");
    }

    [Fact]
    public void UserScopedMessages_AreTheOnesThisRuleWasBuiltFor()
    {
        Messages.Where(t => typeof(IUserScoped).IsAssignableFrom(t)).Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray().ShouldBe(["CreateUserApiKeyCommand", "DeleteUserApiKeyCommand", "ListUserApiKeysRequest"], customMessage: "a new user-scoped message: check the guards above cover it, then add it here");
    }

    [Theory]
    [InlineData(true, true, null, true)]          // names no one: the caller
    [InlineData(true, true, CallerId, true)]      // names the caller
    [InlineData(true, true, 20, false)]           // names someone else
    [InlineData(false, true, CallerId, false)]    // permission not declared UnlessSelf: always required
    [InlineData(true, false, CallerId, false)]    // UnlessSelf on a message the pipe cannot attribute to a user: fails closed
    public void IsWaivedForSelf_OnlyForAUserScopedMessageAboutTheCaller(bool unlessSelf, bool userScoped, int? userId, bool expectedWaived)
    {
        var attribute = new RequiresPermissionAttribute(Permission.UserEdit) { UnlessSelf = unlessSelf };
        IMessage message = userScoped ? new ScopedMessage { UserId = userId } : new UnscopedMessage();

        AuthorizationSpecification<IContext<IMessage>>.IsWaivedForSelf(attribute, message, CallerId).ShouldBe(expectedWaived);
    }

    [Theory]
    [InlineData("ProjectId", 7, true)]          // names the one it changes
    [InlineData("ProjectId", null, false)]      // names none, so it may make one
    [InlineData("ProjectId", 0, false)]
    [InlineData("ProjectId", -1, false)]
    [InlineData("Project", 7, false)]           // a name that is no property of the message: fails closed
    [InlineData("Version", 7, false)]           // no id
    [InlineData(null, 7, false)]                // permission not declared UnlessNamed: always required
    public void IsWaivedForNamed_OnlyForAMessageWithAnIdInThatProperty(string unlessNamed, int? projectId, bool expectedWaived)
    {
        var attribute = new RequiresPermissionAttribute(Permission.ProjectCreate) { UnlessNamed = unlessNamed };

        AuthorizationSpecification<IContext<IMessage>>.IsWaived(attribute, new PublishAppCommand { ProjectId = projectId, Version = "7" }, CallerId).ShouldBe(expectedWaived);
    }

    [Fact]
    public void UnlessNamed_IsDeclaredOnlyWhereItWasDecided_AndNamesAnIdTheOtherPermissionsAreAskedForOn()
    {
        var declared = Messages.SelectMany(t => Attributes(t).Where(a => a.UnlessNamed != null).Select(a => (Message: t, a.Permission, a.UnlessNamed))).ToList();

        declared.Select(d => $"{d.Message.Name}: {d.Permission} unless {d.UnlessNamed}").ShouldBe(["StoreAppSourceCommand: FeedEdit unless ProjectId", "CheckPackageAdviceAccessRequest: ProjectCreate unless ProjectId", "CancelPackageAdviceCommand: ProjectCreate unless ProjectId", "RequestPackageAdviceCommand: ProjectCreate unless ProjectId", "StartAppSetupCommand: ProjectCreate unless ProjectId", "PublishAppCommand: ProjectCreate unless ProjectId"], ignoreOrder: true, "such a message must never make anything when the property is set, whatever happens meanwhile");
        declared.ShouldAllBe(d => d.Message.GetProperty(d.UnlessNamed).PropertyType == typeof(int?) && d.Message.GetProperty(d.UnlessNamed).IsDefined(typeof(ResourceScopeAttribute)));
    }

    [Theory]
    [InlineData(null, new Permission[0])]                                        // about the caller: nothing left to authorize
    [InlineData(CallerId, new Permission[0])]
    [InlineData(20, new[] { Permission.UserView, Permission.UserEdit })]         // about someone else: every permission, in one request
    public async Task Pipe_LeavesTheWaivedPermissionOutOfTheOneAuthorizationRequest(int? userId, Permission[] expectedRequested)
    {
        var authorization = new Mock<Squid.Core.Services.Authorization.IAuthorizationService>();
        var scopeContext = new Mock<Squid.Core.Services.Authorization.Scopes.IResourceScopeContext>();
        var currentUser = new Mock<Squid.Core.Services.Identity.ICurrentUser>();
        var context = new Mock<IContext<IMessage>>();
        var message = new TwoPermissionScopedMessage { UserId = userId };
        Squid.Core.Services.Authorization.MessageAuthorizationRequest requested = null;

        currentUser.Setup(u => u.Id).Returns(CallerId);
        context.Setup(c => c.Message).Returns(message);
        authorization.Setup(a => a.AuthorizeAsync(It.IsAny<Squid.Core.Services.Authorization.MessageAuthorizationRequest>(), It.IsAny<CancellationToken>())).Callback<Squid.Core.Services.Authorization.MessageAuthorizationRequest, CancellationToken>((r, _) => requested = r).ReturnsAsync([]);

        await new AuthorizationSpecification<IContext<IMessage>>(authorization.Object, currentUser.Object, Mock.Of<Squid.Core.Services.Authorization.Scopes.IMessageScopeTargetResolver>(), scopeContext.Object).BeforeExecute(context.Object, CancellationToken.None);

        (requested?.Permissions.ToArray() ?? []).ShouldBe(expectedRequested);
        authorization.Verify(a => a.AuthorizeAsync(It.IsAny<Squid.Core.Services.Authorization.MessageAuthorizationRequest>(), It.IsAny<CancellationToken>()), expectedRequested.Length == 0 ? Times.Never() : Times.Once());
        scopeContext.Verify(s => s.Enter(message, It.Is<Squid.Message.Models.Authorization.ResourceScopeFrame>(f => expectedRequested.Length > 0 || ReferenceEquals(f, Squid.Message.Models.Authorization.ResourceScopeFrame.Unrestricted))), Times.Once, "a message about the caller still enters a frame, and it narrows nothing");
    }

    private static RequiresPermissionAttribute[] Attributes(Type type) => type.GetCustomAttributes<RequiresPermissionAttribute>(true).ToArray();

    private sealed class ScopedMessage : ICommand, IUserScoped
    {
        public int? UserId { get; set; }
    }

    [RequiresPermission(Permission.UserView, UnlessSelf = true)]
    [RequiresPermission(Permission.UserEdit, UnlessSelf = true)]
    private sealed class TwoPermissionScopedMessage : ICommand, IUserScoped
    {
        public int? UserId { get; set; }
    }

    private sealed class UnscopedMessage : ICommand
    {
    }
}
