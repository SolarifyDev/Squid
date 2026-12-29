using System.Net;
using System.Net.Http;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DataSeeding;
using Squid.Core.Services.LiveEvents;
using Squid.Core.Services.Machines.Upgrade;
using Squid.E2ETests.Infrastructure;
using Squid.E2ETests.Routing;
using Squid.Message.Models.LiveEvents;
using Xunit;

namespace Squid.E2ETests.LiveEvents;

/// <summary>
/// Fidelity: medium (mock). The production API host over HTTP with real Postgres and Redis; what an agent reports is put where a health check puts it, because a real agent upgrade needs a machine to replace its binary on (the
/// Linux and Windows upgrade E2Es do that).
/// </summary>
[Trait("Category", "E2E")]
public class MachineUpgradeStreamE2ETests(ApiHostE2EFixture<MachineUpgradeStreamE2ETests> fixture) : IClassFixture<ApiHostE2EFixture<MachineUpgradeStreamE2ETests>>
{
    [Fact]
    public async Task WhoFollowsAnUpgrade_SeesWhatTheAgentReports_WhenItReportsIt()
    {
        var machineId = await SeedMachineAsync();
        var viewer = await RoutingTestUsers.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, [], 1);

        await using var stream = await LiveHttpStream.OpenAsync(fixture.Client, LiveHttpStream.Request(viewer, PathOf(machineId)));

        await stream.Reader.UntilAsync(r => r.Frames.Count == 1, "the first snapshot");
        await ReportAsync(machineId, "Downloading 1.9.16");
        await stream.Reader.UntilAsync(r => r.Frames.Count == 2, "what the agent reported", TimeSpan.FromSeconds(1));

        var last = stream.Reader.Frames[^1];

        last.Name.ShouldBe(LiveEventNames.Snapshot);
        last.Data["log"]!.GetValue<string>().ShouldBe("Downloading 1.9.16");
        last.Data["events"]!.AsArray().ShouldHaveSingleItem()!["message"]!.GetValue<string>().ShouldBe("Upgrade started");
        (await ReadAsync(viewer, machineId, "upgrade-events"))["events"]!.AsArray().ShouldHaveSingleItem()!["message"]!.GetValue<string>().ShouldBe("Upgrade started");
        (await ReadAsync(viewer, machineId, "upgrade-log"))["log"]!.GetValue<string>().ShouldBe("Downloading 1.9.16");
        (await ReadAsync(viewer, machineId, "upgrade-status"))["status"]!["status"]!.GetValue<string>().ShouldBe("IN_PROGRESS");
    }

    [Theory]
    [InlineData("nobody")]
    [InlineData("without a role")]
    [InlineData("of another space")]
    [InlineData("of another space, asking from there", 2)]
    public async Task WhoMayNotReadTheMachine_IsAnsweredTheSameByItsStream(string who, int askedFrom = 1)
    {
        var machineId = await SeedMachineAsync();
        var caller = who switch
        {
            "nobody" => new RoutingCaller("none", "none"),
            "without a role" => await RoutingTestUsers.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, []),
            _ => await RoutingTestUsers.CreateCallerAsync(fixture, BuiltInRoles.SpaceOwner, [], 2)
        };

        var read = await caller.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Get, $"/api/v2/machines/{machineId}/upgrade-events", spaceId: askedFrom);
        var stream = await caller.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Get, PathOf(machineId), spaceId: askedFrom);

        read.Status.ShouldNotBe(HttpStatusCode.OK, read.Raw);
        (stream.Status, stream.Code).ShouldBe((read.Status, read.Code), stream.Raw);
    }

    private static string PathOf(int machineId) => $"/api/v2/machines/{machineId}/upgrade-progress";

    private async Task<JsonNode> ReadAsync(RoutingCaller viewer, int machineId, string what) => (await viewer.SendAsync(fixture.Client, Credential.Jwt, HttpMethod.Get, $"/api/v2/machines/{machineId}/{what}", spaceId: 1)).Data;

    // As the health check of any server does: this one keeps nothing of it in memory.
    private async Task ReportAsync(int machineId, string log)
    {
        await fixture.Run<IUpgradeTracePersistence>(traces => traces.SaveAsync(machineId, new UpgradeTraceSnapshot { Status = new UpgradeStatusPayload { Status = "IN_PROGRESS" }, Events = [new UpgradeEvent { Phase = "A", Kind = "start", Message = "Upgrade started" }], Log = log }, CancellationToken.None));
        fixture.Services.GetRequiredService<ILiveSignal>().Changed(LiveTopic.MachineUpgrade(machineId));
    }

    private async Task<int> SeedMachineAsync()
    {
        var suffix = Guid.NewGuid().ToString("N");
        var machine = new Machine { Name = $"machine-{suffix}", Slug = $"machine-{suffix}", Roles = "[\"web\"]", EnvironmentIds = "[]", SpaceId = 1, Endpoint = $$"""{"CommunicationStyle":"TentaclePolling","SubscriptionId":"sub-{{suffix}}","Thumbprint":"THUMB-{{suffix}}"}""" };

        await fixture.Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(machine);
            await unitOfWork.SaveChangesAsync();
        });

        return machine.Id;
    }
}
