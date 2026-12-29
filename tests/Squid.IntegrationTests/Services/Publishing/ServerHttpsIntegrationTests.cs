using System.Linq;
using Autofac;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Publishing.Https;
using Squid.Core.Settings.Publishing;
using Squid.Message.Commands.Machine;
using Squid.Message.Enums;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Machines;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>Https of a server on the real schema: one row for each server, one request at a time, and an answer only to the request it belongs to.</summary>
public class ServerHttpsIntegrationTests : IntegrationTestBase<ServerHttpsIntegrationTests>
{
    private const int SpaceId = 1;

    public ServerHttpsIntegrationTests() : base("ServerHttps", "squid_it_server_https")
    {
    }

    private async Task<Machine> MachineAsync()
    {
        var machine = new Machine { SpaceId = SpaceId, Name = $"web-{Guid.NewGuid():N}", Slug = $"web-{Guid.NewGuid():N}", Endpoint = """{"CommunicationStyle":"TentaclePolling"}""", EnvironmentIds = "[1]", Roles = """["web"]""", HealthStatus = MachineHealthStatus.Healthy };

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(machine);
            await unitOfWork.SaveChangesAsync();
        });

        return machine;
    }

    private static ServerHttps Wanted(Machine machine, string state = ServerHttpsStates.Starting, string domain = "apps.example.com", DateTimeOffset? at = null) => new() { SpaceId = SpaceId, MachineId = machine.Id, BaseDomain = domain, State = state, ChangedBy = 1, ChangedDate = at ?? DateTimeOffset.UtcNow };

    private Task<int?> BeginAsync(ServerHttps wanted) => Run<IServerHttpsStore, int?>(s => s.BeginAsync(wanted, CancellationToken.None));

    private Task<bool> EndAsync(Machine machine, int attempt, HttpsProxyAnswer answer) => Run<IServerHttpsStore, bool>(s => s.EndAsync(machine.Id, attempt, answer, CancellationToken.None));

    private Task<ServerHttps> FindAsync(Machine machine) => Run<IServerHttpsStore, ServerHttps>(s => s.FindAsync(machine.Id, CancellationToken.None));

    [Fact]
    public async Task OfManyRequestsAtOnce_OneIsTaken_TheFirstTimeAndLater()
    {
        var machine = await MachineAsync();

        (await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => BeginAsync(Wanted(machine))))).Where(a => a != null).ShouldBe([1]);

        await EndAsync(machine, 1, new HttpsProxyAnswer(ServerHttpsStates.Failed, ServerHttpsProblems.PortTaken, "80 nginx"));

        (await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => BeginAsync(Wanted(machine, domain: "other.example.com"))))).Where(a => a != null).ShouldBe([2]);
        (await FindAsync(machine)).ShouldSatisfyAllConditions(h => h.State.ShouldBe(ServerHttpsStates.Starting), h => h.BaseDomain.ShouldBe("other.example.com"), h => h.ResultCode.ShouldBeNull("the reason of the last time is over"), h => h.ResultDetail.ShouldBeNull());
    }

    [Fact]
    public async Task ARequestNobodyWorksOnAnyMore_MakesRoom_AndItsLateAnswerIsNotTaken()
    {
        var machine = await MachineAsync();
        var setting = new HttpsProxySetting();
        await BeginAsync(Wanted(machine, at: DateTimeOffset.UtcNow - setting.LostAfter + TimeSpan.FromMinutes(1)));
        (await BeginAsync(Wanted(machine))).ShouldBeNull();

        var other = await MachineAsync();
        await BeginAsync(Wanted(other, at: DateTimeOffset.UtcNow - setting.LostAfter - TimeSpan.FromMinutes(1)));
        (await BeginAsync(Wanted(other, ServerHttpsStates.Stopping))).ShouldBe(2);

        (await EndAsync(other, 1, new HttpsProxyAnswer(ServerHttpsStates.On))).ShouldBeFalse();
        (await EndAsync(other, 1, new HttpsProxyAnswer(ServerHttpsStates.Off))).ShouldBeFalse();
        (await FindAsync(other)).State.ShouldBe(ServerHttpsStates.Stopping);

        (await EndAsync(other, 2, new HttpsProxyAnswer(ServerHttpsStates.Off))).ShouldBeTrue();
        (await FindAsync(other)).ShouldBeNull();
        (await FindAsync(machine)).ShouldNotBeNull("another server's");
    }

    /// <summary>Stands in for the server; what the scripts do there has tests of its own.</summary>
    private sealed class AnsweringServer(HttpsProxyAnswer answer) : IHttpsProxyOnServer
    {
        public Task<HttpsProxyAnswer> TurnOnAsync(Machine machine, string baseDomain, CancellationToken ct) => Task.FromResult(answer);

        public Task<HttpsProxyAnswer> TurnOffAsync(Machine machine, CancellationToken ct) => Task.FromResult(new HttpsProxyAnswer(ServerHttpsStates.Off));

        public Task<HttpsAppsAnswer> ApplyAppsAsync(Machine machine, HttpsApps apps, CancellationToken ct) => Task.FromResult(new HttpsAppsAnswer(answer, new Dictionary<string, HttpsAppState>()));
    }

    private Task ApplyAsync(Machine machine, int attempt, HttpsProxyAnswer answer) => Run<IServerHttpsService>(s => s.ApplyAsync(new ApplyServerHttpsCommand { MachineId = machine.Id, Attempt = attempt }, CancellationToken.None), b => b.RegisterInstance(new AnsweringServer(answer)).As<IHttpsProxyOnServer>());

    private Task<ServerHttpsDto> GetAsync(Machine machine) => Run<IServerHttpsService, ServerHttpsDto>(s => s.GetAsync(SpaceId, machine.Id, CancellationToken.None));

    [Fact]
    public async Task FromOffToOn_AndBack_WithTheHistoryOfTheServer()
    {
        var machine = await MachineAsync();
        (await GetAsync(machine)).State.ShouldBe(ServerHttpsStates.Off);

        await Run<IServerHttpsService, IUnitOfWork>(async (service, unitOfWork) =>
        {
            (await service.TurnOnAsync(new TurnOnServerHttpsCommand { SpaceId = SpaceId, MachineId = machine.Id, PublicIp = "198.12.34.56", Accepted = true }, CancellationToken.None)).State.ShouldBe(ServerHttpsStates.Starting);
            await unitOfWork.SaveChangesAsync();
        });
        await ApplyAsync(machine, 1, new HttpsProxyAnswer(ServerHttpsStates.On));
        (await GetAsync(machine)).ShouldSatisfyAllConditions(h => h.State.ShouldBe(ServerHttpsStates.On), h => h.BaseDomain.ShouldBe("198-12-34-56.sslip.io"), h => h.Message.ShouldBeNull());

        await Run<IServerHttpsService, IUnitOfWork>(async (service, unitOfWork) =>
        {
            await service.TurnOffAsync(new TurnOffServerHttpsCommand { SpaceId = SpaceId, MachineId = machine.Id }, CancellationToken.None);
            await unitOfWork.SaveChangesAsync();
        });
        await ApplyAsync(machine, 2, null);
        (await GetAsync(machine)).State.ShouldBe(ServerHttpsStates.Off);

        (await Run<IRepository, int>(r => r.QueryNoTracking<Event>(e => e.MachineId == machine.Id && e.Category == EventCategory.DocumentModified).CountAsync())).ShouldBe(2);
    }

    private Task LookAsync(Machine machine, long revision, string code, string detail = null) => Run<IServerHttpsStore>(s => s.RecordLookAsync(machine.Id, revision, code == null ? new HttpsProxyAnswer(ServerHttpsStates.On) { Image = "caddy:one" } : new HttpsProxyAnswer(ServerHttpsStates.Failed, code, detail), CancellationToken.None));

    [Fact]
    public async Task WhatALookFinds_StaysUntilTheNextOneThatKnows_AndGoesWhenItIsTurnedOnAgain()
    {
        var (machine, other) = (await MachineAsync(), await MachineAsync());

        foreach (var one in new[] { machine, other })
        {
            await BeginAsync(Wanted(one));
            await EndAsync(one, 1, new HttpsProxyAnswer(ServerHttpsStates.On));
        }

        await LookAsync(machine, 0, ServerHttpsProblems.PortTaken, "80 nginx");
        await LookAsync(machine, 0, ServerHttpsProblems.ServerDidNotAnswer, "busy");
        await LookAsync(machine, 7, null);      // to another list than the last
        (await FindAsync(machine)).ShouldSatisfyAllConditions(h => h.State.ShouldBe(ServerHttpsStates.On), h => h.WebServerCode.ShouldBe(ServerHttpsProblems.PortTaken), h => h.WebServerDetail.ShouldBe("80 nginx"), h => h.CheckedDate.ShouldNotBeNull());
        (await FindAsync(other)).ShouldSatisfyAllConditions(h => h.WebServerCode.ShouldBeNull(), h => h.CheckedDate.ShouldBeNull());

        await LookAsync(machine, 0, null);
        (await FindAsync(machine)).ShouldSatisfyAllConditions(h => h.WebServerCode.ShouldBeNull(), h => h.WebServerDetail.ShouldBeNull(), h => h.WebServerImage.ShouldBe("caddy:one"), h => h.CheckedDate.ShouldNotBeNull());

        await BeginAsync(Wanted(machine));
        await LookAsync(machine, 0, ServerHttpsProblems.WebServerGone);
        (await FindAsync(machine)).ShouldSatisfyAllConditions(h => h.State.ShouldBe(ServerHttpsStates.Starting), h => h.WebServerCode.ShouldBeNull("it is made anew"), h => h.WebServerImage.ShouldBeNull(), h => h.CheckedDate.ShouldBeNull());
    }

    [Fact]
    public async Task ThisInstallation_HasOneIdThatStays()
    {
        var ids = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Run<IInstallation, string>(i => i.GetIdAsync(CancellationToken.None))));

        ids.Distinct().ShouldHaveSingleItem().Length.ShouldBe(32);
    }

    [Fact]
    public async Task AServerThatIsDeleted_TakesItsRowAlong()
    {
        var machine = await MachineAsync();
        await BeginAsync(Wanted(machine));

        await Run<IRepository>(r => r.ExecuteDeleteAsync<Machine>(m => m.Id == machine.Id));

        (await FindAsync(machine)).ShouldBeNull();
    }
}
