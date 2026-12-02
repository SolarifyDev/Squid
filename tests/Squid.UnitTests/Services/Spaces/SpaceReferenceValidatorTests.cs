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

    [Fact]
    public async Task OnlyTheNewlyAddedIds_AreLookedUp_InOneQuery()
    {
        GivenResources((10, Space), (11, Space));

        await EnsureAsync(Space, [10, 11, 11, 20], [20]);

        _resolver.Verify(r => r.LocateAsync(It.Is<IReadOnlyCollection<int>>(ids => ids.OrderBy(i => i).SequenceEqual(new[] { 10, 11 })), It.IsAny<CancellationToken>()), Times.Once);
    }

    private Task EnsureNoneOfAnotherSpaceAsync(int spaceId, int[] ids) => _sut.EnsureNoneOfAnotherSpaceAsync(spaceId, ResourceKind.Environment, ids, CancellationToken.None);

    [Theory]
    [InlineData(new[] { 10 })]          // own space
    [InlineData(new[] { 99 })]          // matches nothing: the caller keeps it, as its contract says
    [InlineData(new[] { 30 })]          // a resource of no space is shared by every space
    [InlineData(new[] { 10, 99, 30 })]
    [InlineData(new int[0])]
    public async Task NoneOfAnotherSpace_AcceptsOwnMissingAndSpacelessIds(int[] ids)
    {
        GivenResources((10, Space), (20, OtherSpace), (30, null));

        await Should.NotThrowAsync(() => EnsureNoneOfAnotherSpaceAsync(Space, ids));
    }

    [Theory]
    [InlineData(new[] { 20 }, new[] { 20 })]
    [InlineData(new[] { 21, 10, 99, 20, 21 }, new[] { 20, 21 })]
    public async Task NoneOfAnotherSpace_RefusesOnlyTheIdsOfAnotherSpace(int[] ids, int[] expected)
    {
        GivenResources((10, Space), (20, OtherSpace), (21, OtherSpace));

        var refused = await Should.ThrowAsync<ReferencesOutsideSpaceException>(() => EnsureNoneOfAnotherSpaceAsync(Space, ids));

        refused.Ids.ShouldBe(expected);
        refused.Message.ShouldBe($"Environment {string.Join(", ", expected)} not found in space {Space}");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task NoneOfAnotherSpace_RecordOfNoSpace_IsNotChecked(int spaceId)
    {
        await EnsureNoneOfAnotherSpaceAsync(spaceId, [20]);

        _resolver.Invocations.ShouldBeEmpty();
    }

    [Fact]
    public async Task NoneOfAnotherSpace_NullList_LooksNothingUp()
    {
        await _sut.EnsureNoneOfAnotherSpaceAsync(Space, ResourceKind.Environment, null, CancellationToken.None);

        _resolver.Invocations.ShouldBeEmpty();
    }
}
