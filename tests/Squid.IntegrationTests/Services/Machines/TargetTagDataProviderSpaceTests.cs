using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.TargetTags;

namespace Squid.IntegrationTests.Services.Machines;

public class TargetTagDataProviderSpaceTests : IntegrationTestBase<TargetTagDataProviderSpaceTests>
{
    public TargetTagDataProviderSpaceTests() : base("TargetTagDataProviderSpace", "squid_it_target_tag_space")
    {
    }

    [Theory]
    [InlineData(1, 0, 30, new[] { "a1", "b1" }, 2)]
    [InlineData(1, 1, 1, new[] { "b1" }, 2)]
    [InlineData(2, 0, 30, new[] { "a2" }, 1)]
    [InlineData(3, 0, 30, new string[0], 0)]
    public async Task GetSpacePage_ReturnsOnlyTheSpacesTags_AndCountsOnlyThem(int spaceId, int skip, int take, string[] expectedNames, int expectedTotal)
    {
        await SeedAsync(("b1", 1), ("a1", 1), ("a2", 2), ("spaceless", 0));

        await Run<ITargetTagDataProvider>(async provider =>
        {
            var page = await provider.GetSpacePageAsync(spaceId, skip, take).ConfigureAwait(false);

            page.Items.Select(t => t.Name).ShouldBe(expectedNames);
            page.TotalCount.ShouldBe(expectedTotal);
        }).ConfigureAwait(false);
    }

    [Theory]
    [InlineData(1, new[] { "a1", "b1", "spaceless" })]
    [InlineData(2, new[] { "a2", "spaceless" })]
    [InlineData(3, new[] { "spaceless" })]
    [InlineData(null, new[] { "a1", "a2", "b1", "spaceless" })]
    public async Task GetAll_ReturnsTheSpacesTagsAndThoseWithoutASpace_NeverAnotherSpaces(int? spaceId, string[] expectedNames)
    {
        await SeedAsync(("b1", 1), ("a1", 1), ("a2", 2), ("spaceless", 0));

        await Run<ITargetTagDataProvider>(async provider =>
        {
            var tags = await provider.GetAllAsync(spaceId).ConfigureAwait(false);

            tags.Select(t => t.Name).ShouldBe(expectedNames);
        }).ConfigureAwait(false);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(2, false)]
    public async Task GetByIdInSpace_FindsATagOnlyInItsOwnSpace(int spaceId, bool expectedFound)
    {
        var ids = await SeedAsync(("only-in-1", 1));

        await Run<ITargetTagDataProvider>(async provider =>
        {
            var tag = await provider.GetByIdInSpaceAsync(ids[0], spaceId).ConfigureAwait(false);

            (tag != null).ShouldBe(expectedFound);
        }).ConfigureAwait(false);
    }

    private async Task<List<int>> SeedAsync(params (string Name, int SpaceId)[] tags)
    {
        var ids = new List<int>();

        await Run<ITargetTagDataProvider>(async provider =>
        {
            foreach (var (name, spaceId) in tags)
            {
                var tag = new TargetTag { Name = name, SpaceId = spaceId };

                await provider.AddAsync(tag).ConfigureAwait(false);
                ids.Add(tag.Id);
            }
        }).ConfigureAwait(false);

        return ids;
    }
}
