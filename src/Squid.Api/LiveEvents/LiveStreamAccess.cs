using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;

namespace Squid.Api.LiveEvents;

/// <summary>Reads the followed work as any client would, through the Mediator; throws when there is no such work or the caller may not read it.</summary>
public delegate Task LiveStreamRead(IMediator mediator, CancellationToken ct);

/// <summary>
/// Whether whoever sent a request may read the work it follows, now: the request's sign-in or key is checked, and the read sent, as if the request had just come in. So the answer is that of the read itself, at the start of a
/// stream and later on. Each time on a flow and in a scope of its own: whatever the request itself resolved was decided when it came in, and <c>HttpContextAccessor</c> clears the holder it replaces.
/// </summary>
public sealed class LiveStreamAccess(IServiceScopeFactory scopes, IHttpContextAccessor httpContextAccessor, IAuthorizationPolicyProvider policies)
{
    public Task EnsureAsync(HttpRequest request, LiveStreamRead read, CancellationToken ct)
    {
        using (ExecutionContext.SuppressFlow()) return Task.Run(() => ReadAgainAsync(request, read, ct), CancellationToken.None);
    }

    private async Task ReadAgainAsync(HttpRequest request, LiveStreamRead read, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();

        // Before anything is resolved: a scope decides who its caller is only once.
        var again = httpContextAccessor.HttpContext = SameRequest(request, scope.ServiceProvider, ct);

        await SignInAsync(again).ConfigureAwait(false);
        await read(scope.ServiceProvider.GetRequiredService<IMediator>(), ct).ConfigureAwait(false);
    }

    private static HttpContext SameRequest(HttpRequest request, IServiceProvider services, CancellationToken ct)
    {
        var context = new DefaultHttpContext { RequestServices = services, RequestAborted = ct };

        foreach (var header in request.Headers) context.Request.Headers[header.Key] = header.Value;

        return context;
    }

    private async Task SignInAsync(HttpContext context)
    {
        var policy = await policies.GetDefaultPolicyAsync().ConfigureAwait(false);
        var signIn = await context.RequestServices.GetRequiredService<IPolicyEvaluator>().AuthenticateAsync(policy, context).ConfigureAwait(false);

        if (!signIn.Succeeded)
            throw new UnauthorizedAccessException("The sign-in or key of this request is no longer valid");
    }
}
