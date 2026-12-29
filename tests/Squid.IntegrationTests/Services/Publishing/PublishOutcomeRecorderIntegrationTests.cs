using Moq;
using Autofac;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.Core.Services.Publishing.ServerVolumes;
using Squid.Message.Models.Publishing;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>Integration tier: the handlers the real container gives a deployment, on a real task row: the recorder is among them and the row keeps every target's outcome.</summary>
public class PublishOutcomeRecorderIntegrationTests : IntegrationTestBase<PublishOutcomeRecorderIntegrationTests>
{
    public PublishOutcomeRecorderIntegrationTests() : base("PublishOutcome", "squid_it_publish_outcome")
    {
    }

    private static string Line(string verb, params (string Key, string Value)[] values) => $"##squid[{verb} {string.Join(' ', values.Select(v => $"{v.Key}=\"{Convert.ToBase64String(Encoding.UTF8.GetBytes(v.Value))}\""))}]";

    private async Task<int> InsertTaskAsync(string json)
    {
        var task = new ServerTask { Name = "Deploy", Description = "", State = "Executing", ServerTaskType = "Deploy", BusinessProcessState = "", ConcurrencyTag = "", ErrorMessage = "", JobId = "", JSON = json, DataVersion = Guid.NewGuid().ToByteArray(), QueueTime = DateTimeOffset.UtcNow };

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(task);
            await unitOfWork.SaveChangesAsync();
        });

        return task.Id;
    }

    private Task<string> StoredAsync(int taskId) => Run<IRepository, string>(r => r.QueryNoTracking<ServerTask>(t => t.Id == taskId).Select(t => t.JSON).SingleAsync());

    [Fact]
    public async Task TheDeploymentsHandlers_KeepTheOutcomeOfEveryTarget_WhenTheyReportAtTheSameTime()
    {
        var taskId = await InsertTaskAsync("{\"other\":true}");
        var machines = Enumerable.Range(1, 8).Select(i => new Machine { Id = i, Name = $"m{i}" }).ToList();

        await Run<IDeploymentLifecycle>(async lifecycle =>
        {
            lifecycle.Initialize(new DeploymentTaskContext { ServerTaskId = taskId, AllTargets = machines, Deployment = new Deployment { Id = 1 } });

            await Task.WhenAll(machines.Select(m => lifecycle.EmitAsync(Output(m.Name, m.Id == 3 ? Line("publishFailure", ("code", "port_mismatch"), ("detail", "3000")) : Line("publishResult", ("port", $"808{m.Id}"), ("host", "10.0.0.5"))), CancellationToken.None)));
        });

        var stored = await StoredAsync(taskId);
        var outcomes = PublishOutcomeJson.Read(stored).ToDictionary(o => o.MachineId);

        stored.ShouldContain("\"other\"");
        outcomes.Count.ShouldBe(8, "no target's outcome may be lost to another's write");
        outcomes[1].ShouldSatisfyAllConditions(o => o.Port.ShouldBe(8081), o => o.Host.ShouldBe("10.0.0.5"));
        outcomes[3].ShouldSatisfyAllConditions(o => o.FailureCode.ShouldBe(PublishFailureCodes.PortMismatch), o => o.FailureDetail.ShouldBe("3000"));
    }

    // Retention deletes deployments, so what a deployment has to find on a server is kept apart from them.
    [Fact]
    public async Task TheVolumesWithAnAppsFiles_AreRemembered_ByServerAndFolder()
    {
        var machines = new[] { await InsertMachineAsync("a"), await InsertMachineAsync("b") };

        await ReportAsync(machines[0], "/data", 1);
        await ReportAsync(machines[0], "/data", 2, before: 1);
        await ReportAsync(machines[1], "/data", 1);
        await ReportAsync(machines[0], "/other", 3);
        await ReportAsync(machines[0], "/data", 4, before: 2);
        await ReportAsync(machines[0], "/data", 4, before: 2);

        var stored = await FilesAsync();
        stored.Where(v => v.MachineId == machines[0].Id && v.Folder == "/data").Select(v => v.Volume).ShouldBe([Volume(4), Volume(2)], "the newest first, and none that is gone");
        stored.Single(v => v.MachineId == machines[1].Id).Volume.ShouldBe(Volume(1));
        stored.Single(v => v.Folder == "/other").ShouldSatisfyAllConditions(v => v.Volume.ShouldBe(Volume(3)), v => (v.SpaceId, v.AppName, v.EnvironmentName).ShouldBe((1, "Shop", "Test")));

        (await Run<IServerVolumeStore, ServerVolume>(s => s.ForgetFilesAsync(8, stored[0].Id, CancellationToken.None))).ShouldBeNull("it is another app's");
        var current = stored.Single(v => v.Volume == Volume(4));
        (await Run<IServerVolumeStore, ServerVolume>(s => s.ForgetFilesAsync(7, current.Id, CancellationToken.None))).Id.ShouldBe(current.Id);
        (await FilesAsync()).Select(v => (v.MachineId, v.Folder)).ShouldBe([(machines[1].Id, "/data"), (machines[0].Id, "/other")], ignoreOrder: true, "both of that folder there, and no other");

        await Run<IRepository>(r => r.ExecuteDeleteAsync<Machine>(m => m.Id == machines[0].Id, CancellationToken.None));
        (await FilesAsync()).Select(v => v.MachineName).ShouldBe([machines[1].Name, machines[0].Name], ignoreOrder: true, "the files are still on it");
    }

    [Fact]
    public async Task ADatabase_IsKnownBeforeItsRun_AndHasToBeThereOnlyOnceTheServerSaidSo()
    {
        const string volume = "squid-shop-p7-e3-database-data";
        var machine = await InsertMachineAsync("db-1");
        ServerVolume Row() => new() { SpaceId = 1, MachineId = machine.Id, MachineName = machine.Name, Volume = volume, Kind = ServerVolumeKinds.Database, ProjectId = 7, EnvironmentId = 3, AppName = "Shop", EnvironmentName = "Test", IsMade = false };
        async Task<ServerVolume> KnownAsync() => (await Run<IServerVolumeStore, List<ServerVolume>>(s => s.FindDatabasesAsync(7, CancellationToken.None))).ShouldHaveSingleItem();

        await Run<IServerVolumeStore>(s => s.ExpectDatabaseAsync(Row(), CancellationToken.None));
        await Run<IServerVolumeStore>(s => s.ExpectDatabaseAsync(Row(), CancellationToken.None));
        (await KnownAsync()).ShouldSatisfyAllConditions(v => v.IsMade.ShouldBeFalse(), v => v.Version.ShouldBeNull());

        await Run<IDeploymentLifecycle>(async lifecycle =>
        {
            lifecycle.Initialize(new DeploymentTaskContext { AllTargets = [machine], Project = new Project { Id = 7, SpaceId = 1, Name = "Shop" }, Environment = new Squid.Core.Persistence.Entities.Deployments.Environment { Id = 3, Name = "Test" }, Deployment = new Deployment { Id = 1 } });

            await lifecycle.EmitAsync(Output(machine.Name, Line("databaseVolume", ("volume", volume), ("version", "17"))), CancellationToken.None);
        });

        (await KnownAsync()).ShouldSatisfyAllConditions(v => v.IsMade.ShouldBeTrue(), v => v.Version.ShouldBe(17));
        (await FilesAsync()).ShouldBeEmpty("a database is no kept folder: nothing that lists or deletes those may touch it");
    }

    // The app is online by then.
    [Fact]
    public async Task FilesThatCannotBeRecorded_AreNoFailureOfTheDeployment()
    {
        var machine = await InsertMachineAsync("web-1");
        var store = new Mock<IServerVolumeStore>();
        store.Setup(s => s.RecordFilesAsync(It.IsAny<IReadOnlyList<ServerVolume>>(), It.IsAny<CancellationToken>())).ThrowsAsync(new DbUpdateException("the database is away"));

        await Should.NotThrowAsync(() => ReportAsync(machine, "/data", 1, with: b => b.RegisterInstance(store.Object).As<IServerVolumeStore>()));

        store.Verify(s => s.RecordFilesAsync(It.IsAny<IReadOnlyList<ServerVolume>>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    private static string Volume(int number) => $"squid-shop-p7-e3-files-{number}";

    private Task<List<ServerVolume>> FilesAsync() => Run<IServerVolumeStore, List<ServerVolume>>(s => s.FindFilesAsync(7, CancellationToken.None));

    private Task ReportAsync(Machine machine, string folder, int volume, int? before = null, Action<ContainerBuilder> with = null) => Run<IDeploymentLifecycle>(async lifecycle =>
    {
        lifecycle.Initialize(new DeploymentTaskContext { AllTargets = [machine], Project = new Project { Id = 7, SpaceId = 1, Name = "Shop" }, Environment = new Squid.Core.Persistence.Entities.Deployments.Environment { Id = 3, Name = "Test" }, Deployment = new Deployment { Id = 1 } });

        await lifecycle.EmitAsync(Output(machine.Name, Line("keptFiles", ("folder", folder), ("volume", Volume(volume)), ("before", before == null ? "" : Volume(before.Value)))), CancellationToken.None);
    }, with);

    private async Task<Machine> InsertMachineAsync(string name)
    {
        var machine = new Machine { Name = name, Slug = name, SpaceId = 1, IsDisabled = false, Roles = "[]", EnvironmentIds = "[]", Endpoint = "{}" };

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(machine);
            await unitOfWork.SaveChangesAsync();
        });

        return machine;
    }

    [Fact]
    public async Task OutputWithNoReport_LeavesTheTaskAlone()
    {
        var taskId = await InsertTaskAsync("{}");

        await Run<IDeploymentLifecycle>(async lifecycle =>
        {
            lifecycle.Initialize(new DeploymentTaskContext { ServerTaskId = taskId, AllTargets = [new Machine { Id = 1, Name = "m1" }], Deployment = new Deployment { Id = 1 } });

            await lifecycle.EmitAsync(Output("m1", "just a log line"), CancellationToken.None);
        });

        (await StoredAsync(taskId)).ShouldBe("{}");
    }

    private static ScriptOutputReceivedEvent Output(string machine, string line) => new(new DeploymentEventContext { StepDisplayOrder = 1, MachineName = machine, ScriptResult = new ScriptExecutionResult { Success = true, OutputStreamed = true, LogLines = [line] } });
}
