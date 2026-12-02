using System.Linq;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Spaces;
using Squid.Core.Services.Spaces.Exceptions;
using Squid.Message.Enums;
using Squid.Message.Models.Authorization;

namespace Squid.UnitTests.Services.Spaces;

public class SpaceReferenceValidatorTests
{
    private const int Space = 1;
    private const int OtherSpace = 2;

    private readonly Mock<IResourceScopeResolver> _resolver = new();
    private readonly SpaceReferenceValidator _sut;

    public SpaceReferenceValidatorTests()
    {
        var registry = new Mock<IResourceScopeResolverRegistry>();

        registry.Setup(r => r.Get(ResourceKind.Environment)).Returns(_resolver.Object);

        _sut = new SpaceReferenceValidator(registry.Object);
    }

    private void GivenResources(params (int Id, int? SpaceId)[] resources) => _resolver.Setup(r => r.LocateAsync(It.IsAny<IReadOnlyCollection<int>>(), It.IsAny<CancellationToken>())).ReturnsAsync((IReadOnlyCollection<int> ids, CancellationToken _) => resources.Where(r => ids.Contains(r.Id)).Select(r => new LocatedResource(ResourceKind.Environment, r.Id, r.SpaceId, [])).ToList());

    private Task EnsureAsync(int spaceId, int[] ids, int[] stored = null) => _sut.EnsureInSpaceAsync(spaceId, ResourceKind.Environment, ids, stored ?? [], CancellationToken.None);

    [Theory]
    [InlineData(new[] { 10 }, null)]               // every id in the space
    [InlineData(new[] { 10, 10, 11 }, null)]       // duplicates
    [InlineData(new[] { 30 }, null)]               // a resource of no space is shared by every space
    [InlineData(new[] { 10, 20 }, new[] { 20 })]   // a stored id of another space is kept untouched
    [InlineData(new[] { 99 }, new[] { 99 })]       // a stored id that no longer exists is kept untouched
    [InlineData(new int[0], null)]                 // no reference
    public async Task AcceptedReferences_DoNotThrow(int[] ids, int[] stored)
    {
        GivenResources((10, Space), (11, Space), (20, OtherSpace), (30, null));

        await Should.NotThrowAsync(() => EnsureAsync(Space, ids, stored));
    }

    [Theory]
    [InlineData(new[] { 20 }, null, new[] { 20 })]               // another space
    [InlineData(new[] { 99 }, null, new[] { 99 })]               // missing
    [InlineData(new[] { 10, 99, 20, 20 }, null, new[] { 20, 99 })] // only the bad ones, once each, in order
    [InlineData(new[] { 20, 21 }, new[] { 20 }, new[] { 21 })]   // a newly added one next to a stored one
    public async Task ReferencesOutsideTheSpace_AreRefused_NamingOnlyTheBadIds(int[] ids, int[] stored, int[] expected)
    {
        GivenResources((10, Space), (20, OtherSpace), (21, OtherSpace));

        var refused = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => EnsureAsync(Space, ids, stored));

        refused.Ids.ShouldBe(expected);
        refused.Kind.ShouldBe(ResourceKind.Environment);
        refused.SpaceId.ShouldBe(Space);
        refused.Message.ShouldBe($"Environment {string.Join(", ", expected)} not found in space {Space}");
    }

    [Fact]
    public async Task TheRefusal_NeverNamesTheSpaceTheIdBelongsTo()
    {
        GivenResources((20, 777));

        var refused = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => EnsureAsync(Space, [20]));

        refused.Message.ShouldNotContain("777");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task RecordOfNoSpace_IsNotChecked(int spaceId)
    {
        await EnsureAsync(spaceId, [20, 99]);

        _resolver.Invocations.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(new int[0], null)]
    [InlineData(new[] { 20 }, new[] { 20 })]
    public async Task NothingNewlyAdded_LooksNothingUp(int[] ids, int[] stored)
    {
        await EnsureAsync(Space, ids, stored);

        _resolver.Invocations.ShouldBeEmpty();
    }

    [Fact]
    public async Task NullLists_AreNoReference()
    {
        await _sut.EnsureInSpaceAsync(Space, ResourceKind.Environment, null, null, CancellationToken.None);

        _resolver.Invocations.ShouldBeEmpty();
    }

    // ── Ids that exist in another space only (registration by agents and scripts in the field) ──

    private Task EnsureNoneInOtherSpaceAsync(int spaceId, int[] ids, int[] stored = null) => _sut.EnsureNoneInOtherSpaceAsync(spaceId, ResourceKind.Environment, ids, stored ?? [], CancellationToken.None);

    [Theory]
    [InlineData(new[] { 10 }, null)]               // in the space
    [InlineData(new[] { 30 }, null)]               // a resource of no space
    [InlineData(new[] { 99 }, null)]               // missing: stored as it always was
    [InlineData(new[] { 10, 99, 30 }, null)]       // all of them together
    [InlineData(new[] { 10, 20 }, new[] { 20 })]   // a stored id of another space is kept untouched
    [InlineData(new int[0], null)]
    public async Task NoneInOtherSpace_AcceptsEverythingButAnotherSpace(int[] ids, int[] stored)
    {
        GivenResources((10, Space), (20, OtherSpace), (30, null));

        await Should.NotThrowAsync(() => EnsureNoneInOtherSpaceAsync(Space, ids, stored));
    }

    [Theory]
    [InlineData(new[] { 20 }, null, new[] { 20 })]
    [InlineData(new[] { 21, 99, 10, 20, 20 }, null, new[] { 20, 21 })]   // only the ids of another space, once each, in order
    [InlineData(new[] { 20, 21 }, new[] { 20 }, new[] { 21 })]
    public async Task NoneInOtherSpace_RefusesIdsOfAnotherSpace_TheSameWay(int[] ids, int[] stored, int[] expected)
    {
        GivenResources((10, Space), (20, OtherSpace), (21, 777));

        var refused = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => EnsureNoneInOtherSpaceAsync(Space, ids, stored));

        refused.Ids.ShouldBe(expected);
        refused.Message.ShouldBe($"Environment {string.Join(", ", expected)} not found in space {Space}");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task NoneInOtherSpace_RecordOfNoSpace_IsNotChecked(int spaceId)
    {
        await EnsureNoneInOtherSpaceAsync(spaceId, [20]);

        _resolver.Invocations.ShouldBeEmpty();
    }

    [Fact]
    public async Task OnlyTheNewlyAddedIds_AreLookedUp_InOneQuery()
    {
        GivenResources((10, Space), (11, Space));

        await EnsureAsync(Space, [10, 11, 11, 20], [20]);

        _resolver.Verify(r => r.LocateAsync(It.Is<IReadOnlyCollection<int>>(ids => ids.OrderBy(i => i).SequenceEqual(new[] { 10, 11 })), It.IsAny<CancellationToken>()), Times.Once);
    }
}
