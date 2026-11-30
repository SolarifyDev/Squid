using Mediator.Net.Pipeline;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Identity;

namespace Squid.Core.Middlewares.Authorization;

public static class AuthorizationMiddleware
{
    public static void UseAuthorization<TContext>(this IPipeConfigurator<TContext> configurator)
        where TContext : IContext<IMessage>
    {
        if (configurator.DependencyScope == null)
        {
            throw new DependencyScopeNotConfiguredException(
                $"IDependencyScope is not configured. Please ensure {nameof(IAuthorizationService)}, {nameof(ICurrentUser)}, {nameof(IMessageScopeTargetResolver)} and {nameof(IResourceScopeContext)} are registered properly.");
        }

        var authorizationService = configurator.DependencyScope.Resolve<IAuthorizationService>();
        var currentUser = configurator.DependencyScope.Resolve<ICurrentUser>();
        var targetResolver = configurator.DependencyScope.Resolve<IMessageScopeTargetResolver>();
        var scopeContext = configurator.DependencyScope.Resolve<IResourceScopeContext>();

        configurator.AddPipeSpecification(new AuthorizationSpecification<TContext>(authorizationService, currentUser, targetResolver, scopeContext));
    }
}
