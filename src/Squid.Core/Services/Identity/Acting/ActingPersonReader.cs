using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Squid.Message.Constants;

namespace Squid.Core.Services.Identity.Acting;

public interface IActingPersonReader : IScopedDependency
{
    /// <summary>Whoever sends the current request, to be kept with the work they ask for. Throws for a call without a person's own web sign-in or an API key: nothing else can be checked again later.</summary>
    ActingPerson Current(int spaceId);
}

public sealed class ActingPersonReader(ICurrentUser currentUser, IRequestProvenanceAccessor provenance, IHttpContextAccessor httpContextAccessor = null) : IActingPersonReader
{
    public ActingPerson Current(int spaceId)
    {
        if (currentUser.IsInternal || currentUser.Id is not > 0) throw new ActingPersonLostException("nobody is signed in");

        if (provenance.Current.ApiKeyId is { } keyId) return new ActingPerson(currentUser.Id.Value, spaceId, keyId, null);

        return new ActingPerson(currentUser.Id.Value, spaceId, null, SignInVersion());
    }

    // As the sign-in itself is checked: one made before the version existed carries none, which counts as 0.
    private int SignInVersion()
    {
        if (httpContextAccessor?.HttpContext?.User.Identity is not ClaimsIdentity { AuthenticationType: AuthenticationSchemeConstants.JwtSessionAuthenticationType } session)
            throw new ActingPersonLostException("the call carries neither a web sign-in nor an API key");

        return int.TryParse(session.FindFirst(SquidClaimTypes.SignInVersion)?.Value ?? "0", NumberStyles.None, CultureInfo.InvariantCulture, out var version) ? version : throw new ActingPersonLostException("the web sign-in cannot be read");
    }
}
