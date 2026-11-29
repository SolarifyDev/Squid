using System.Runtime.ExceptionServices;
using Mediator.Net.Pipeline;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Identity;
using Squid.Message.Attributes;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Middlewares.Authorization;

public class AuthorizationSpecification<TContext> : IPipeSpecification<TContext>
    where TContext : IContext<IMessage>
{
    private readonly IAuthorizationService _authorizationService;
    private readonly ICurrentUser _currentUser;
    private readonly IMessageScopeTargetResolver _targetResolver;
    private readonly IResourceScopeContext _scopeContext;

    public AuthorizationSpecification(IAuthorizationService authorizationService, ICurrentUser currentUser, IMessageScopeTargetResolver targetResolver, IResourceScopeContext scopeContext)
    {
        _authorizationService = authorizationService;
        _currentUser = currentUser;
        _targetResolver = targetResolver;
        _scopeContext = scopeContext;
    }

    public bool ShouldExecute(TContext context, CancellationToken cancellationToken) => true;

    public async Task BeforeExecute(TContext context, CancellationToken cancellationToken)
    {
        var messageType = context.Message.GetType();
        var attributes = messageType.GetCustomAttributes(typeof(RequiresPermissionAttribute), true).Cast<RequiresPermissionAttribute>().ToList();
        var spaceId = (context.Message as Message.Contracts.ISpaceScoped)?.SpaceId;

        await AuthorizeAsync(context.Message, attributes, spaceId, cancellationToken).ConfigureAwait(false);

        _scopeContext.Enter(context.Message, BuildScopeFrame(attributes, spaceId));
    }

    private async Task AuthorizeAsync(object message, List<RequiresPermissionAttribute> attributes, int? spaceId, CancellationToken cancellationToken)
    {
        if (attributes.Count == 0) return;

        // P1-D.6 (Phase-7): bypass keyed off IsInternal, NOT off
        // Id == InternalUser.Id. Pre-fix any ApiUser stuck in a non-HTTP DI
        // scope returned 8888 from its Id getter and the equality check
        // silently bypassed every permission check on the command. The
        // IsInternal boolean is set on the concrete implementation type so
        // a stray Id collision can no longer impersonate internal context.
        if (_currentUser.IsInternal) return;

        // Pre-fix: `if (_currentUser.Id == null) return;` ALSO bypassed —
        // any auth flow that produced a null Id (no token, malformed token,
        // missing claim) would silently skip authorization on a permissioned
        // command. Now we throw so the failure is loud and the request is
        // rejected.
        if (_currentUser.Id == null)
            throw new PermissionDeniedException(
                attributes[0].Permission,
                "Authorization rejected: user identity not resolved. Either no valid auth token, " +
                "or the request is in a non-HTTP scope without InternalUser. Fail-closed safety check (P1-D.6).");

        EnsureSpaceContext(attributes, spaceId);

        var targets = await _targetResolver.ResolveAsync(message, cancellationToken).ConfigureAwait(false);

        foreach (var attr in attributes)
            await _authorizationService.EnsurePermissionAsync(new PermissionCheckRequest { UserId = _currentUser.Id.Value, Permission = attr.Permission, SpaceId = spaceId, Targets = targets }, cancellationToken).ConfigureAwait(false);
    }

    public Task Execute(TContext context, CancellationToken cancellationToken) => Task.CompletedTask;

    public Task AfterExecute(TContext context, CancellationToken cancellationToken)
    {
        _scopeContext.Exit(context.Message);

        return Task.CompletedTask;
    }

    public Task OnException(Exception ex, TContext context)
    {
        _scopeContext.Exit(context.Message);

        ExceptionDispatchInfo.Capture(ex).Throw();
        return Task.CompletedTask;
    }

    private static void EnsureSpaceContext(List<RequiresPermissionAttribute> attributes, int? spaceId)
    {
        foreach (var attr in attributes)
        {
            if (attr.Permission.GetScope() == PermissionScope.SpaceOnly && spaceId == null)
                throw new PermissionDeniedException(attr.Permission, "SpaceOnly permission requires SpaceId context. Command must implement ISpaceScoped.");
        }
    }

    private ResourceScopeFrame BuildScopeFrame(List<RequiresPermissionAttribute> attributes, int? spaceId)
    {
        if (attributes.Count == 0 || _currentUser.IsInternal || _currentUser.Id == null) return ResourceScopeFrame.Unrestricted;

        return new ResourceScopeFrame(_currentUser.Id, attributes.Select(a => a.Permission).ToList(), spaceId);
    }
}
