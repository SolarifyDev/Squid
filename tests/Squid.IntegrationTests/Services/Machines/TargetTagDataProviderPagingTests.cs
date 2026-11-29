using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.TargetTags;

namespace Squid.IntegrationTests.Services.Machines;

public class TargetTagDataProviderPagingTests : TestBase
{
    public TargetTagDataProviderPagingTests() : base("TargetTagDataProviderPaging", "squid_it_target_tag_paging")
    {
    }

    [Theory]
    [InlineData(0, int.MaxValue, new[] { "alpha", "bravo", "charlie", "delta" })]
    [InlineData(0, 2, new[] { "alpha", "bravo" })]
    [InlineData(1, 2, new[] { "bravo", "charlie" })]
    [InlineData(3, 30, new[] { "delta" })]
    [InlineData(10, 30, new string[0])]
    public async Task GetPage_ReturnsTheRequestedSliceByName_AndTheTotalCountWhateverThePage(int skip, int take, string[] expectedNames)
    {
        await SeedAsync("delta", "bravo", "alpha", "charlie");

        await Run<ITargetTagDataProvider>(async provider =>
        {
            var page = await provider.GetPageAsync(skip, take).ConfigureAwait(false);

            page.Items.Select(t => t.Name).ShouldBe(expectedNames);
            page.TotalCount.ShouldBe(4);
        }).ConfigureAwait(false);
    }

    private Task SeedAsync(params string[] names) => Run<ITargetTagDataProvider>(async provider =>
    {
        foreach (var name in names) await provider.AddAsync(new TargetTag { Name = name, SpaceId = 1 }).ConfigureAwait(false);
    });
}
