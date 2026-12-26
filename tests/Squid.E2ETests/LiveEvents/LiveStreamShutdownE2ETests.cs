using System.Diagnostics;
using Shouldly;
using Squid.Core.Services.DataSeeding;
using Squid.E2ETests.Routing;
using Squid.Message.Models.LiveEvents;
using Xunit;

namespace Squid.E2ETests.LiveEvents;

/// <summary>Fidelity: HIGH. A server that is replaced while people follow a deployment on it, on real Kestrel: they are asked to come back at once, instead of holding the host's 30 second wait for open answers.</summary>
[Trait("Category", "E2E")]
public class LiveStreamShutdownE2ETests : IClassFixture<LiveTaskE2EFixture<LiveStreamShutdownE2ETests>>
{
    private readonly LiveTaskE2EFixture<LiveStreamShutdownE2ETests> _fixture;

    public LiveStreamShutdownE2ETests(LiveTaskE2EFixture<LiveStreamShutdownE2ETests> fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task StoppingAServer_AsksItsReadersToComeBack_AndDoesNotWaitForThem()
    {
        var person = await RoutingTestUsers.CreateCallerAsync(_fixture, BuiltInRoles.SpaceOwner, [], 1);
        var taskId = await _fixture.QueueDeploymentAsync("true");
        var streams = new List<LiveHttpStream>();

        for (var i = 0; i < 5; i++) streams.Add(await _fixture.FollowAsync(person, taskId));
        foreach (var stream in streams) await stream.Reader.UntilAsync(r => r.Events.Count > 0, "the snapshot", TimeSpan.FromSeconds(60));

        var clock = Stopwatch.StartNew();
        var stopping = _fixture.StopHostAsync();
        foreach (var stream in streams) await stream.Reader.UntilDoneAsync(TimeSpan.FromSeconds(20));
        await stopping.WaitAsync(TimeSpan.FromSeconds(25));

        clock.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(25), "the host did not wait its 30 seconds for open streams");
        foreach (var stream in streams) stream.Reader.Frames[^1].ShouldSatisfyAllConditions(f => f.Name.ShouldBe(LiveEventNames.Ended), f => f.Data["reason"]!.GetValue<string>().ShouldBe(LiveEndReasons.Reconnect));
    }
}
