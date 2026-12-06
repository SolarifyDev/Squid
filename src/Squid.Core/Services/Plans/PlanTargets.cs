using Squid.Core.Services.Authorization.Scopes;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans;

/// <summary>The resources a message names through its <c>[ResourceScope]</c> declarations, each located (its space, and the environments it sits in), as a plan preview reports them.</summary>
public static class PlanTargets
{
    public static async Task<List<PlanTargetDto>> ResolveAsync(IResourceScopeResolverRegistry resolvers, object message, CancellationToken ct)
    {
        var targets = new List<PlanTargetDto>();

        foreach (var declaration in MessageScopeDeclarations.For(message.GetType()))
        {
            var ids = MessageScopeDeclarations.ReadIds(declaration, message).ToList();

            if (ids.Count == 0) continue;

            var located = await resolvers.Get(declaration.Kind).LocateAsync(ids, ct).ConfigureAwait(false);

            targets.AddRange(ids.Select(id => Target(declaration, id, located.FirstOrDefault(l => l.Id == id))));
        }

        return targets;
    }

    private static PlanTargetDto Target(ResourceScopeDeclaration declaration, int id, LocatedResource located) => new() { Kind = declaration.Kind, Id = id, Path = declaration.Path, Found = located != null, SpaceId = located?.SpaceId, Placements = located?.Targets.ToList() ?? [] };
}
