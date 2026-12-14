using System.Runtime.ExceptionServices;
using Mediator.Net.Pipeline;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Identity;
using Squid.Message.Attributes;
using Squid.Message.Constants;
using Squid.Message.Contracts;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;
using Squid.Message.Requests.Deployments.Runbook;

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

        var frame = await AuthorizeAsync(context.Message, attributes, spaceId, cancellationToken).ConfigureAwait(false);

        _scopeContext.Enter(context.Message, frame);
    }

    // Returns the caller's grants for the rest of the message (lists, mid-flow checks); internal callers and unpermissioned messages narrow nothing.
    private async Task<ResourceScopeFrame> AuthorizeAsync(object message, List<RequiresPermissionAttribute> attributes, int? spaceId, CancellationToken cancellationToken)
    {
        if (attributes.Count == 0) return ResourceScopeFrame.Unrestricted;

        // P1-D.6 (Phase-7): bypass keyed off IsInternal, NOT off
        // Id == InternalUser.Id. Pre-fix any ApiUser stuck in a non-HTTP DI
        // scope returned 8888 from its Id getter and the equality check
        // silently bypassed every permission check on the command. The
        // IsInternal boolean is set on the concrete implementation type so
        // a stray Id collision can no longer impersonate internal context.
        if (_currentUser.IsInternal) return ResourceScopeFrame.Unrestricted;

        // Pre-fix: `if (_currentUser.Id == null) return;` ALSO bypassed —
        // any auth flow that produced a null Id (no token, malformed token,
        // missing claim) would silently skip authorization on a permissioned
        // command. Now we throw so the failure is loud and the request is
        // rejected.
        if (_currentUser.Id == null)
            throw new PermissionDeniedException(
                attributes[0].ForMessage(message),
                "Authorization rejected: user identity not resolved. Either no valid auth token, " +
                "or the request is in a non-HTTP scope without InternalUser. Fail-closed safety check (P1-D.6).");

        var required = RequiredPermissions(attributes, message, _currentUser.Id.Value);

        if (required.Count == 0) return ResourceScopeFrame.Unrestricted;

        var permissions = required.Select(a => a.ForMessage(message)).ToList();
        if (spaceId == null && message is IRunbookRunReadRequest)
            spaceId = await ResolveRunbookRunSpaceAsync(_currentUser.Id.Value, message, permissions, cancellationToken).ConfigureAwait(false);

        EnsureSpaceContext(permissions, spaceId);

        var request = new MessageAuthorizationRequest(_currentUser.Id.Value, spaceId, permissions, ct => _targetResolver.ResolveAsync(message, ct))
        {
            ResolveSpaces = ct => _targetResolver.ResolveSpacesAsync(message, ct),
            ChangesResources = message is ICommand
        };

        var grants = await _authorizationService.AuthorizeAsync(request, cancellationToken).ConfigureAwait(false);

        return new ResourceScopeFrame(grants);
    }

    // A message about the caller's own resources needs none of its UnlessSelf permissions, so they are left out of the one authorization request; with nothing left it narrows nothing.
    private static List<RequiresPermissionAttribute> RequiredPermissions(List<RequiresPermissionAttribute> attributes, object message, int callerId) => attributes.Where(a => !IsWaivedForSelf(a, message, callerId)).ToList();

    /// <summary>"Acts on their own resource, or holds the permission": a permission declared <c>UnlessSelf</c> is waived when the <see cref="IUserScoped"/> message names the caller (or no one, which means the caller). Anything else needs the permission.</summary>
    public static bool IsWaivedForSelf(RequiresPermissionAttribute attribute, object message, int callerId) => attribute.UnlessSelf && message is IUserScoped scoped && (scoped.UserId ?? callerId) == callerId;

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

    private async Task<int> ResolveRunbookRunSpaceAsync(int userId, object message, List<Permission> permissions, CancellationToken cancellationToken)
    {
        foreach (var permission in permissions)
        {
            if (!await _authorizationService.HoldsPermissionAnywhereAsync(userId, permission, cancellationToken).ConfigureAwait(false))
                throw new PermissionDeniedException(permission, $"Permission denied: {permission}.");
        }

        var spaces = await _targetResolver.ResolveSpacesAsync(message, cancellationToken).ConfigureAwait(false);
        if (spaces.SpaceIds.Count == 0)
            throw new ResourceInUngrantedSpaceException(0, null);

        if (spaces.SpaceIds.Count > 1)
            throw new ResourcesInSeveralSpacesException(spaces.SpaceIds);

        var targetSpaceId = spaces.SpaceIds.Single();
        foreach (var permission in permissions)
        {
            var grantsInTargetSpace = await _authorizationService.GetScopeGrantsAsync(
                new ResourceScopeRequest
                {
                    UserId = userId,
                    SpaceId = targetSpaceId,
                    Permission = permission
                },
                cancellationToken).ConfigureAwait(false);

            if (grantsInTargetSpace.Count == 0)
                throw new ResourceInUngrantedSpaceException(targetSpaceId, null);
        }

        return targetSpaceId;
    }

    private static void EnsureSpaceContext(List<Permission> permissions, int? spaceId)
    {
        foreach (var permission in permissions)
        {
            if (permission.GetScope() == PermissionScope.SpaceOnly && spaceId == null)
                throw new PermissionDeniedException(permission, "SpaceOnly permission requires SpaceId context. Command must implement ISpaceScoped.");
        }
    }
}
