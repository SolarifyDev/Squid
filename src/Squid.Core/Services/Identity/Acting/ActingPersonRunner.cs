using System.Globalization;
using System.Security.Claims;
using Autofac.Core;
using Autofac.Extensions.DependencyInjection;
using Microsoft.AspNetCore.Http;
using Squid.Core.Middlewares.SpaceScope;
using Squid.Core.Services.Plans.Approvals;

namespace Squid.Core.Services.Identity.Acting;

/// <summary>
/// Sends messages later as the person who asked for them then. No message takes an <see cref="ActingPerson"/>: only code of this server that kept one itself can use it.
/// </summary>
public interface IActingPersonRunner : IScopedDependency
{
    /// <summary>
    /// Runs <paramref name="work"/> as if the person had just sent a request: permissions, membership of the space, the rules for AI agents and the audit all see them, not the server. Throws
    /// <see cref="ActingPersonLostException"/> when what they used then no longer stands.
    /// </summary>
    Task<T> RunAsync<T>(ActingPerson person, Func<IMediator, CancellationToken, Task<T>> work, CancellationToken ct);
}

/// <summary>
/// The identity is a request without a network, set as the ambient <c>HttpContext</c>, the one place every identity check reads. It lives on a flow and in a scope of its own: nothing of the job around it is borrowed, and
/// nothing of the person is left behind.
/// </summary>
public sealed class ActingPersonRunner(ILifetimeScope scope, IHttpContextAccessor httpContextAccessor) : IActingPersonRunner
{
    public Task<T> RunAsync<T>(ActingPerson person, Func<IMediator, CancellationToken, Task<T>> work, CancellationToken ct)
    {
        using (ExecutionContext.SuppressFlow()) return Task.Run(() => RunOnCleanFlowAsync(person, work, ct), CancellationToken.None);
    }

    private async Task<T> RunOnCleanFlowAsync<T>(ActingPerson person, Func<IMediator, CancellationToken, Task<T>> work, CancellationToken ct)
    {
        var principal = await BuildPrincipalAsync(person, ct).ConfigureAwait(false);

        await using var workScope = RootScope().BeginLifetimeScope();

        // Before anything is resolved: a scope decides who its caller is only once.
        httpContextAccessor.HttpContext = RequestOf(person, principal, workScope, ct);

        try
        {
            using var decided = person.HasDecided ? workScope.Resolve<IPersonBehindCall>().RunApprovedPlan() : null;

            return await work(workScope.Resolve<IMediator>(), ct).ConfigureAwait(false);
        }
        finally
        {
            httpContextAccessor.HttpContext = null;
        }
    }

    private async Task<ClaimsPrincipal> BuildPrincipalAsync(ActingPerson person, CancellationToken ct)
    {
        await using var lookupScope = RootScope().BeginLifetimeScope();

        return await lookupScope.Resolve<IActingPrincipalFactory>().BuildAsync(person, ct).ConfigureAwait(false);
    }

    private ILifetimeScope RootScope() => (scope as ISharingLifetimeScope)?.RootLifetimeScope ?? scope;

    private static HttpContext RequestOf(ActingPerson person, ClaimsPrincipal principal, ILifetimeScope workScope, CancellationToken ct)
    {
        var context = new DefaultHttpContext { User = principal, RequestServices = new AutofacServiceProvider(workScope), RequestAborted = ct };

        context.Request.Headers[SpaceScopeHeaders.SpaceId] = person.SpaceId.ToString(CultureInfo.InvariantCulture);

        return context;
    }
}
