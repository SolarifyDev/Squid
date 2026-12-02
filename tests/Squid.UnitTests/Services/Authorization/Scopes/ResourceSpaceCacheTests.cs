using System.Linq;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Settings.Authorization;
using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.UnitTests.Services.Authorization.Scopes;

/// <summary>
/// The resource → space cache behind <see cref="MessageScopeTargetResolver.ResolveSpacesAsync"/>: known ids cost no query, unknown ids cost
/// the one resolver query the scope check would run anyway (and that query is not repeated for the same message), ids that match nothing are
/// never remembered, and the cache never holds more than its capacity.
/// </summary>
public class ResourceSpaceCacheTests
{
    private readonly Mock<IResourceScopeResolver> _projects = new();
    private readonly ResourceSpaceCache _cache = new(new ResourceSpaceCacheSetting());

    public ResourceSpaceCacheTests()
    {
        _projects.Setup(r => r.Kind).Returns(ResourceKind.Project);
        _projects.Setup(r => r.LocateAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync((IReadOnlyCollection<int> ids, CancellationToken _) => ids.Where(id => id < 900).Select(id => new LocatedResource(ResourceKind.Project, id, id == 7 ? null : id % 10, [new ResourceScopeTarget(id, 10)])).ToList());
    }

    [Fact]
    public async Task KnownIds_AreAnsweredFromTheCache_WithoutAQuery()
    {
        _cache.Remember([new LocatedResource(ResourceKind.Project, 3, 2, [])]);

        (await Resolver().ResolveSpacesAsync(new ProjectMessage { Ids = [3] }, CancellationToken.None)).SpaceIds.ShouldBe([2]);

        LocateCalls().ShouldBe(0);
    }

    [Fact]
    public async Task UnknownIds_AreQueriedOnce_AndRememberedForTheNextRequest()
    {
        (await Resolver().ResolveSpacesAsync(new ProjectMessage { Ids = [1, 2] }, CancellationToken.None)).SpaceIds.ShouldBe([1, 2], ignoreOrder: true);
        (await Resolver().ResolveSpacesAsync(new ProjectMessage { Ids = [2, 1] }, CancellationToken.None)).SpaceIds.ShouldBe([1, 2], ignoreOrder: true);

        LocateCalls().ShouldBe(1);
    }

    [Fact]
    public async Task IdsThatMatchNothing_AreNeverRemembered()
    {
        (await Resolver().ResolveSpacesAsync(new ProjectMessage { Ids = [999] }, CancellationToken.None)).SpaceIds.ShouldBeEmpty();
        (await Resolver().ResolveSpacesAsync(new ProjectMessage { Ids = [999] }, CancellationToken.None)).SpaceIds.ShouldBeEmpty();

        _cache.TryGet(ResourceKind.Project, 999, out _).ShouldBeFalse();
        LocateCalls().ShouldBe(2);
    }

    [Fact]
    public async Task AResourceOfNoSpace_IsRemembered_ButAddsNoSpace()
    {
        (await Resolver().ResolveSpacesAsync(new ProjectMessage { Ids = [7] }, CancellationToken.None)).SpaceIds.ShouldBeEmpty();

        _cache.TryGet(ResourceKind.Project, 7, out var spaceId).ShouldBeTrue();
        spaceId.ShouldBeNull();
    }

    [Fact]
    public async Task TheQueryThatFoundTheSpaces_AlsoAnswersTheScopeTargets_OfTheSameMessage()
    {
        var resolver = Resolver();
        var message = new ProjectMessage { Ids = [4] };

        await resolver.ResolveSpacesAsync(message, CancellationToken.None);
        var targets = await resolver.ResolveAsync(message, CancellationToken.None);

        targets.ShouldBe([new ResourceScopeTarget(4, 10)]);
        LocateCalls().ShouldBe(1);
    }

    [Fact]
    public async Task ScopeTargets_OfAMessageWhoseSpacesCameFromTheCache_StillReadTheirPlacements()
    {
        _cache.Remember([new LocatedResource(ResourceKind.Project, 4, 4, [])]);
        var resolver = Resolver();
        var message = new ProjectMessage { Ids = [4] };

        await resolver.ResolveSpacesAsync(message, CancellationToken.None);
        await resolver.ResolveAsync(message, CancellationToken.None);

        LocateCalls().ShouldBe(1);
    }

    // Only a found resource of no space of a kind shared by every space (a system team) is a system resource; a missing id, a resource of a
    // space, and a resource of no space of an unbound kind (a project here) are not — from a fresh query and from the cache alike.
    [Theory]
    [InlineData(true, 7, true)]
    [InlineData(true, 3, false)]
    [InlineData(true, 999, false)]
    [InlineData(false, 7, false)]
    [InlineData(false, 3, false)]
    [InlineData(false, 999, false)]
    public async Task IncludesSystem_OnlyForAFoundResourceOfNoSpace_OfAKindSharedByEverySpace(bool systemKind, int id, bool expected)
    {
        _projects.Setup(r => r.IsSystemWhenSpaceless).Returns(systemKind);

        var fresh = await Resolver().ResolveSpacesAsync(new ProjectMessage { Ids = [id] }, CancellationToken.None);
        var cached = await Resolver().ResolveSpacesAsync(new ProjectMessage { Ids = [id] }, CancellationToken.None);

        fresh.IncludesSystem.ShouldBe(expected);
        cached.IncludesSystem.ShouldBe(expected);
    }

    // A space derived from data that can change (an owners team's) is read again for every message, so a change is seen at once.
    [Fact]
    public async Task AResourceWhoseSpaceIsNotFixed_IsNeverRemembered_AndIsReadForEveryMessage()
    {
        var spaceOfFive = (int?)3;
        _projects.Setup(r => r.LocateAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => [new LocatedResource(ResourceKind.Project, 5, spaceOfFive, []) { SpaceIsFixed = false }]);

        var before = await Resolver().ResolveSpacesAsync(new ProjectMessage { Ids = [5] }, CancellationToken.None);
        spaceOfFive = null;
        var after = await Resolver().ResolveSpacesAsync(new ProjectMessage { Ids = [5] }, CancellationToken.None);

        before.SpaceIds.ShouldBe([3]);
        after.SpaceIds.ShouldBeEmpty();
        _cache.TryGet(ResourceKind.Project, 5, out _).ShouldBeFalse();
        LocateCalls().ShouldBe(2);
    }

    [Fact]
    public void Remember_SkipsResourcesWhoseSpaceIsNotFixed()
    {
        _cache.Remember([new LocatedResource(ResourceKind.Team, 1, 2, []) { SpaceIsFixed = false }, new LocatedResource(ResourceKind.Team, 2, 2, [])]);

        _cache.TryGet(ResourceKind.Team, 1, out _).ShouldBeFalse();
        _cache.TryGet(ResourceKind.Team, 2, out _).ShouldBeTrue();
    }

    [Fact]
    public async Task ASystemResourceAndAResourceOfASpace_ReportBoth()
    {
        _projects.Setup(r => r.IsSystemWhenSpaceless).Returns(true);

        var spaces = await Resolver().ResolveSpacesAsync(new ProjectMessage { Ids = [7, 3] }, CancellationToken.None);

        spaces.SpaceIds.ShouldBe([3]);
        spaces.IncludesSystem.ShouldBeTrue();
    }

    [Theory]
    [InlineData(3, 5, 3)]
    [InlineData(10, 5, 5)]
    [InlineData(0, 5, 5)]
    public void TheCache_NeverHoldsMoreThanItsCapacity(int capacity, int remembered, int maxHeld)
    {
        var cache = new ResourceSpaceCache(new ResourceSpaceCacheSetting { Capacity = capacity });

        cache.Remember(Enumerable.Range(1, remembered).Select(id => new LocatedResource(ResourceKind.Project, id, 1, [])));

        cache.Count.ShouldBeLessThanOrEqualTo(maxHeld);
        cache.TryGet(ResourceKind.Project, remembered, out _).ShouldBeTrue("the latest fact is always kept");
    }

    [Fact]
    public void Capacity_DefaultsInCode()
    {
        new ResourceSpaceCacheSetting().EffectiveCapacity.ShouldBe(ResourceSpaceCacheSetting.DefaultCapacity);
    }

    private MessageScopeTargetResolver Resolver() => new(Mock.Of<IResourceScopeResolverRegistry>(r => r.Get(ResourceKind.Project) == _projects.Object), _cache);

    private int LocateCalls() => _projects.Invocations.Count(i => i.Method.Name == nameof(IResourceScopeResolver.LocateAsync));

    private class ProjectMessage
    {
        [ResourceScope(ResourceKind.Project)]
        public List<int> Ids { get; set; } = [];
    }
}
