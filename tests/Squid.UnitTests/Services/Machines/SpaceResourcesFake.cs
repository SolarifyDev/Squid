using System.Linq;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Spaces;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.UnitTests.Services.Machines;

/// <summary>A real <see cref="SpaceReferenceValidator"/> over resources held in memory: each kind's resolver locates only the ids added here.</summary>
public sealed class SpaceResourcesFake
{
    private readonly Dictionary<(ResourceKind Kind, int Id), int?> _spaces = new();

    public SpaceResourcesFake()
    {
        var registry = new Mock<IResourceScopeResolverRegistry>();

        registry.Setup(r => r.Get(It.IsAny<ResourceKind>())).Returns((ResourceKind kind) => Resolver(kind));

        Validator = new SpaceReferenceValidator(registry.Object);
    }

    public SpaceReferenceValidator Validator { get; }

    public SpaceResourcesFake Add(ResourceKind kind, int id, int? spaceId)
    {
        _spaces[(kind, id)] = spaceId;

        return this;
    }

    private IResourceScopeResolver Resolver(ResourceKind kind)
    {
        var resolver = new Mock<IResourceScopeResolver>();

        resolver.Setup(r => r.LocateAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync((IReadOnlyCollection<int> ids, CancellationToken _) => ids.Where(id => _spaces.ContainsKey((kind, id))).Select(id => new LocatedResource(kind, id, _spaces[(kind, id)], [])).ToList());

        return resolver.Object;
    }
}
