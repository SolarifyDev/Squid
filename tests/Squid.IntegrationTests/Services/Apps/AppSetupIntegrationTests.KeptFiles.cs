using Squid.Message.Models.Publishing;

namespace Squid.IntegrationTests.Services.Apps;

/// <summary>The folder an app keeps, given with a run. The person is gone when it publishes, so the run has to know the three answers apart: nothing said, a folder, and none any more.</summary>
public partial class AppSetupIntegrationTests
{
    [Theory]
    [InlineData(null, null)]
    [InlineData("/data", "/data")]
    [InlineData("", "")]
    public async Task TheKeptFolder_IsKnownToTheRun_AndPublishedWithIt(string given, string stored)
    {
        var (_, state) = await PublishedAppRunAsync(c => c.KeepFolder = given);

        state.Run.KeepFolder.ShouldBe(stored);
        (await InputAsync(state, PlanInputNames.KeepFolder) ?? "").ShouldBe(given ?? "");
    }

    // Published again after a repair, it still has it.
    [Fact]
    public async Task ARepairedRun_StillKeepsTheFolder()
    {
        var (_, first) = await PublishedAppRunAsync(c => c.KeepFolder = "/data");

        await FailAsync(first, ListensOn("3000"));
        await GoOnAsync();

        var second = await StateAsync(first.Run.Id);
        second.Attempt.Number.ShouldBe(2, $"{second.Run.ResultCode} {second.Run.ResultDetail}");
        (await InputAsync(second, PlanInputNames.KeepFolder)).ShouldBe("/data");
    }
}
