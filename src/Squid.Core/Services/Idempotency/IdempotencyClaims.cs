using Squid.Core.Services.Identity;
using Squid.Message.Contracts;
using Squid.Message.Models.Idempotency;

namespace Squid.Core.Services.Idempotency;

/// <summary>
/// Scopes a key to who sent it and where: the signed-in user, the API key that authenticated the request (0 for a session, so two agents
/// sharing one service account never collide), the space the command works in (0 for none) and the command's type.
/// </summary>
public sealed class IdempotencyClaims(ICurrentUser currentUser, IRequestProvenanceAccessor provenance, IdempotencyRequestHash requestHash) : IScopedDependency
{
    /// <summary>Null when no signed-in caller sent the command: an anonymous key would be shared by everyone, so it is not honoured.</summary>
    public IdempotencyClaim For(object command, string key)
    {
        if (currentUser?.Id is not { } userId || currentUser.IsInternal) return null;

        return new IdempotencyClaim(userId, provenance?.Current.ApiKeyId ?? 0, SpaceOf(command), command.GetType().FullName, key, requestHash.Of(command));
    }

    private static int SpaceOf(object command) => (command as ISpaceScoped)?.SpaceId ?? 0;
}
