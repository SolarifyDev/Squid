using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.Core.Services.Authorization.Scopes;

public sealed class MessageScopeTargetResolver(IResourceScopeResolverRegistry registry, IResourceSpaceCache spaceCache) : IMessageScopeTargetResolver
{
    private static readonly HashSet<ResourceKind> InsideAProject = [ResourceKind.Project, ResourceKind.Release, ResourceKind.Deployment, ResourceKind.DeploymentProcess, ResourceKind.DeploymentStep, ResourceKind.DeploymentAction, ResourceKind.Channel, ResourceKind.ServerTask, ResourceKind.VariableSet, ResourceKind.Interruption];

    // What each declaration of a message located, kept for the rest of the request so placements found while finding spaces are not read twice.
    private readonly Dictionary<object, Dictionary<ResourceScopeDeclaration, IReadOnlyList<LocatedResource>>> _located = new(ReferenceEqualityComparer.Instance);

    public async Task<IReadOnlyList<ResourceScopeTarget>> ResolveAsync(object message, CancellationToken ct)
    {
        var declarations = MessageScopeDeclarations.For(message.GetType());

        if (declarations.Count == 0) return [];

        var perProperty = await ResolveEachAsync(declarations, message, ct).ConfigureAwait(false);

        return ResourceScopeTargets.Combine(perProperty);
    }

    public async Task<ResourceSpaces> ResolveSpacesAsync(object message, CancellationToken ct)
    {
        var spaces = new HashSet<int>();
        var includesSystem = false;

        foreach (var declaration in MessageScopeDeclarations.For(message.GetType()))
        {
            var found = await SpacesOfAsync(declaration, message, ct).ConfigureAwait(false);

            spaces.UnionWith(BoundSpaces(found));
            includesSystem |= IsSystem(declaration, found);
        }

        return new ResourceSpaces(spaces, includesSystem);
    }

    public async Task<bool> NamesMissingAsync(object message, CancellationToken ct)
    {
        foreach (var declaration in MessageScopeDeclarations.For(message.GetType()).Where(d => InsideAProject.Contains(d.Kind)))
        {
            var located = await LocateAsync(declaration, message, ct).ConfigureAwait(false);

            if (MessageScopeDeclarations.ReadIds(declaration, message).Except(located.Select(resource => resource.Id)).Any()) return true;
        }

        return false;
    }

    private async Task<IReadOnlyList<IReadOnlyList<ResourceScopeTarget>>> ResolveEachAsync(IReadOnlyList<ResourceScopeDeclaration> declarations, object message, CancellationToken ct)
    {
        var perProperty = new List<IReadOnlyList<ResourceScopeTarget>>();

        foreach (var declaration in declarations)
            perProperty.Add(await ResolveDeclarationAsync(declaration, message, ct).ConfigureAwait(false));

        return perProperty;
    }

    private async Task<IReadOnlyList<ResourceScopeTarget>> ResolveDeclarationAsync(ResourceScopeDeclaration declaration, object message, CancellationToken ct)
    {
        if (IsSpaceOnly(declaration)) return [];

        var located = await LocateAsync(declaration, message, ct).ConfigureAwait(false);

        return located.SelectMany(resource => resource.Targets).Distinct().ToList();
    }

    // A kind that only belongs to a space has no placement a role's scope could restrict, so there is nothing to read for it.
    private bool IsSpaceOnly(ResourceScopeDeclaration declaration) => registry.Get(declaration.Kind) is SpaceOnlyResourceScopeResolver;

    // The space of every resource of the declaration that exists, null for one of no space; ids that match nothing are left out.
    private async Task<IReadOnlyList<int?>> SpacesOfAsync(ResourceScopeDeclaration declaration, object message, CancellationToken ct)
    {
        var ids = MessageScopeDeclarations.ReadIds(declaration, message).ToList();
        var cached = ids.Select(id => (Known: spaceCache.TryGet(declaration.Kind, id, out var spaceId), SpaceId: spaceId)).ToList();

        if (cached.All(entry => entry.Known)) return cached.Select(entry => entry.SpaceId).ToList();

        var located = await LocateAsync(declaration, message, ct).ConfigureAwait(false);

        return located.Select(resource => resource.SpaceId).ToList();
    }

    private bool IsSystem(ResourceScopeDeclaration declaration, IReadOnlyList<int?> found) => found.Any(spaceId => spaceId == null) && registry.Get(declaration.Kind).IsSystemWhenSpaceless;

    private async Task<IReadOnlyList<LocatedResource>> LocateAsync(ResourceScopeDeclaration declaration, object message, CancellationToken ct)
    {
        var byDeclaration = LocatedFor(message);

        if (byDeclaration.TryGetValue(declaration, out var known)) return known;

        var located = await QueryAsync(declaration, message, ct).ConfigureAwait(false);

        spaceCache.Remember(located);

        return byDeclaration[declaration] = located;
    }

    private async Task<IReadOnlyList<LocatedResource>> QueryAsync(ResourceScopeDeclaration declaration, object message, CancellationToken ct)
    {
        var ids = MessageScopeDeclarations.ReadIds(declaration, message).ToList();

        if (ids.Count == 0) return [];

        var resolver = registry.Get(declaration.Kind);
        var located = await resolver.LocateAsync(ids, ct).ConfigureAwait(false);
        var missing = ids.Except(located.Select(resource => resource.Id)).ToList();

        if (missing.Count == 0 || resolver is not IDeletedResourceLocator deleted) return located;

        return [.. located, .. await deleted.LocateDeletedAsync(missing, ct).ConfigureAwait(false)];
    }

    private Dictionary<ResourceScopeDeclaration, IReadOnlyList<LocatedResource>> LocatedFor(object message)
    {
        if (!_located.TryGetValue(message, out var byDeclaration)) _located[message] = byDeclaration = new Dictionary<ResourceScopeDeclaration, IReadOnlyList<LocatedResource>>();

        return byDeclaration;
    }

    private static IEnumerable<int> BoundSpaces(IEnumerable<int?> spaceIds) => spaceIds.Where(spaceId => spaceId.HasValue).Select(spaceId => spaceId.Value);
}
