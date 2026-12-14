using System.Linq;
using Mediator.Net.Context;
using Mediator.Net.Contracts;
using Squid.Core.Middlewares.Authorization;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Identity;
using Squid.Message.Attributes;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Message.Requests.Deployments.Process;
using Squid.Message.Requests.Deployments.Process.Step;
using Squid.Message.Requests.Deployments.Runbook;

namespace Squid.UnitTests.Middlewares;

public class RunbookPermissionDeclarationTests
{
    [Theory]
    [InlineData(typeof(CreateRunbookCommand), Permission.RunbookEdit)]
    [InlineData(typeof(UpdateRunbookCommand), Permission.RunbookEdit)]
    [InlineData(typeof(CopyRunbookCommand), Permission.RunbookEdit)]
    [InlineData(typeof(DeleteRunbookCommand), Permission.RunbookEdit)]
    [InlineData(typeof(PublishRunbookCommand), Permission.RunbookPublish)]
    [InlineData(typeof(GetRunbookEligibleEnvironmentsRequest), Permission.RunbookRun)]
    [InlineData(typeof(RunRunbookCommand), Permission.RunbookRun)]
    [InlineData(typeof(CancelRunbookRunCommand), Permission.RunbookRun)]
    [InlineData(typeof(GetRunbookRequest), Permission.RunbookView)]
    [InlineData(typeof(GetRunbooksRequest), Permission.RunbookView)]
    [InlineData(typeof(GetRunbookRunsRequest), Permission.RunbookView)]
    [InlineData(typeof(GetRunbookRunRequest), Permission.RunbookView)]
    [InlineData(typeof(GetRunbookRunLogsRequest), Permission.RunbookView)]
    public void RunbookMessages_RequireContextSpecificPermission(Type messageType, Permission permission)
    {
        var attributes = messageType.GetCustomAttributes(typeof(RequiresPermissionAttribute), inherit: true)
            .Cast<RequiresPermissionAttribute>()
            .ToList();

        attributes.ShouldContain(attribute => attribute.Permission == permission);
        attributes.ShouldNotContain(attribute => attribute.Permission == Permission.ProcessView);
        attributes.ShouldNotContain(attribute => attribute.Permission == Permission.ProcessEdit);
    }

    [Theory]
    [InlineData(typeof(GetDeploymentProcessRequest))]
    [InlineData(typeof(GetDeploymentStepRequest))]
    [InlineData(typeof(GetDeploymentStepsRequest))]
    [InlineData(typeof(ListDeploymentStepsRequest))]
    [InlineData(typeof(CreateDeploymentStepCommand))]
    [InlineData(typeof(UpdateDeploymentStepCommand))]
    [InlineData(typeof(DeleteDeploymentStepCommand))]
    [InlineData(typeof(ReorderDeploymentStepsCommand))]
    [InlineData(typeof(UpdateDeploymentStepOrderCommand))]
    public void RunbookProcessScopedMessages_DeclareRunbookResourceScopeOnRunbookId(Type messageType)
    {
        var declarations = MessageScopeDeclarations.For(messageType);

        declarations.ShouldContain(d => d.Kind == ResourceKind.Runbook && d.Path == nameof(IRunbookProcessScoped.RunbookId));
    }

    [Theory]
    [InlineData(null, Permission.ProcessView)]
    [InlineData(0, Permission.ProcessView)]
    [InlineData(-1, Permission.ProcessView)]
    [InlineData(42, Permission.RunbookView)]
    public void RequiresPermissionAttribute_ForMessage_OnlySwitchesToRunbookContextForPositiveRunbookId(int? runbookId, Permission expected)
    {
        var attribute = new RequiresPermissionAttribute(Permission.ProcessView) { InRunbookContext = Permission.RunbookView };
        var message = new GetDeploymentProcessRequest { Id = 1, RunbookId = runbookId };

        attribute.ForMessage(message).ShouldBe(expected);
    }

    [Fact]
    public async Task RunbookRunReadRequest_WithoutSpaceId_InUngrantedSpace_ThrowsResourceInUngrantedSpace_NotForbidden()
    {
        var auth = new Mock<IAuthorizationService>();
        var currentUser = new Mock<ICurrentUser>();
        var targets = new Mock<IMessageScopeTargetResolver>();
        var scopeContext = new Mock<IResourceScopeContext>();

        currentUser.Setup(u => u.Id).Returns(10);
        auth.Setup(a => a.HoldsPermissionAnywhereAsync(10, Permission.RunbookView, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        targets.Setup(t => t.ResolveSpacesAsync(It.IsAny<object>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ResourceSpaces([2], false));
        auth.Setup(a => a.GetScopeGrantsAsync(It.Is<ResourceScopeRequest>(r => r.UserId == 10 && r.SpaceId == 2 && r.Permission == Permission.RunbookView), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<RoleScopeGrant>());

        var spec = new AuthorizationSpecification<IContext<IMessage>>(auth.Object, currentUser.Object, targets.Object, scopeContext.Object);
        var context = new Mock<IContext<IMessage>>();
        context.Setup(c => c.Message).Returns(new GetRunbookRunRequest { RunId = 99 });

        var ex = await Should.ThrowAsync<ResourceInUngrantedSpaceException>(() => spec.BeforeExecute(context.Object, CancellationToken.None));
        ex.ResourceSpaceId.ShouldBe(2);
        ex.Message.ShouldBe(ResourceNotFoundException.PublicMessage);
        auth.Verify(a => a.AuthorizeAsync(It.IsAny<MessageAuthorizationRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RunbookRunReadRequest_WithoutSpaceId_MissingRun_ThrowsSameResourceNotFoundWhenPermissionHeldElsewhere()
    {
        var auth = new Mock<IAuthorizationService>();
        var currentUser = new Mock<ICurrentUser>();
        var targets = new Mock<IMessageScopeTargetResolver>();
        var scopeContext = new Mock<IResourceScopeContext>();

        currentUser.Setup(u => u.Id).Returns(10);
        auth.Setup(a => a.HoldsPermissionAnywhereAsync(10, Permission.RunbookView, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        targets.Setup(t => t.ResolveSpacesAsync(It.IsAny<object>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ResourceSpaces([], false));

        var spec = new AuthorizationSpecification<IContext<IMessage>>(auth.Object, currentUser.Object, targets.Object, scopeContext.Object);
        var context = new Mock<IContext<IMessage>>();
        context.Setup(c => c.Message).Returns(new GetRunbookRunLogsRequest { RunId = 999999 });

        var ex = await Should.ThrowAsync<ResourceInUngrantedSpaceException>(() => spec.BeforeExecute(context.Object, CancellationToken.None));
        ex.Message.ShouldBe(ResourceNotFoundException.PublicMessage);
    }

    [Fact]
    public async Task RunbookRunReadRequest_WithoutSpaceId_WithoutPermissionAnywhere_ThrowsPermissionDeniedBeforeResolvingSpaces()
    {
        var auth = new Mock<IAuthorizationService>();
        var currentUser = new Mock<ICurrentUser>();
        var targets = new Mock<IMessageScopeTargetResolver>();
        var scopeContext = new Mock<IResourceScopeContext>();

        currentUser.Setup(u => u.Id).Returns(10);
        auth.Setup(a => a.HoldsPermissionAnywhereAsync(10, Permission.RunbookView, It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var spec = new AuthorizationSpecification<IContext<IMessage>>(auth.Object, currentUser.Object, targets.Object, scopeContext.Object);
        var context = new Mock<IContext<IMessage>>();
        context.Setup(c => c.Message).Returns(new GetRunbookRunRequest { RunId = 99 });

        var ex = await Should.ThrowAsync<PermissionDeniedException>(() => spec.BeforeExecute(context.Object, CancellationToken.None));
        ex.Permission.ShouldBe(Permission.RunbookView);
        targets.Verify(t => t.ResolveSpacesAsync(It.IsAny<object>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RunbookRunReadRequest_WithoutSpaceId_InGrantedSpace_AuthorizesAgainstResolvedSpace()
    {
        var auth = new Mock<IAuthorizationService>();
        var currentUser = new Mock<ICurrentUser>();
        var targets = new Mock<IMessageScopeTargetResolver>();
        var scopeContext = new Mock<IResourceScopeContext>();

        currentUser.Setup(u => u.Id).Returns(10);
        auth.Setup(a => a.HoldsPermissionAnywhereAsync(10, Permission.RunbookView, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        targets.Setup(t => t.ResolveSpacesAsync(It.IsAny<object>(), It.IsAny<CancellationToken>())).ReturnsAsync(new ResourceSpaces([1], false));
        auth.Setup(a => a.GetScopeGrantsAsync(It.Is<ResourceScopeRequest>(r => r.UserId == 10 && r.SpaceId == 1 && r.Permission == Permission.RunbookView), It.IsAny<CancellationToken>()))
            .ReturnsAsync([RoleScopeGrant.Unrestricted]);
        auth.Setup(a => a.AuthorizeAsync(It.IsAny<MessageAuthorizationRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var spec = new AuthorizationSpecification<IContext<IMessage>>(auth.Object, currentUser.Object, targets.Object, scopeContext.Object);
        var context = new Mock<IContext<IMessage>>();
        context.Setup(c => c.Message).Returns(new GetRunbookRunRequest { RunId = 99 });

        await spec.BeforeExecute(context.Object, CancellationToken.None);

        auth.Verify(a => a.AuthorizeAsync(It.Is<MessageAuthorizationRequest>(r => r.SpaceId == 1 && r.Permissions.Contains(Permission.RunbookView)), It.IsAny<CancellationToken>()), Times.Once);
    }
}
