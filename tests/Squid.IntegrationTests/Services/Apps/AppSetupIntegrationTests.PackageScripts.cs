using System.IO.Compression;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Commands.Apps;
using Squid.Message.Constants;
using Squid.Message.Enums.Apps;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Publishing;

namespace Squid.IntegrationTests.Services.Apps;

/// <summary>A package with PreDeploy or PostDeploy scripts, which an app never runs: its run ends with their names until whoever starts one agrees, and the next version is not asked about.</summary>
public partial class AppSetupIntegrationTests
{
    private const string ScriptedPackage = "Acme.Scripted";

    private static byte[] WithScripts(string name, string content)
    {
        using var buffer = new MemoryStream();

        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (entry, text) in new[] { (name, content), ("PreDeploy.sh", "echo pre"), ("postdeploy.ps1", "echo post") })
            {
                using var writer = new StreamWriter(zip.CreateEntry(entry).Open());
                writer.Write(text);
            }
        }

        return buffer.ToArray();
    }

    private async Task<World> SetUpWithScriptsAsync()
    {
        var world = await SetUpAsync();

        foreach (var version in new[] { "1.0.0", "1.0.1" }) await PushAsync(world.SpaceId, ScriptedPackage, version, WithScripts("index.html", version));

        return world;
    }

    private async Task<AppSetupRun> RunScriptedAsync(World world, Action<StartAppSetupCommand> change = null)
    {
        var run = await StartAsync(world, change: c =>
        {
            c.PackageId = ScriptedPackage;
            change?.Invoke(c);
        });

        await RunQueuedAsync();

        return (await StateAsync(run.Id)).Run;
    }

    [Fact]
    public async Task ARunOfAPackageWithScripts_EndsWithTheirNames_UntilSomebodyAgrees_AndTheNextVersionIsNotAsked()
    {
        var world = await SetUpWithScriptsAsync();

        var refused = await RunScriptedAsync(world);

        (refused.Status, refused.ResultCode, refused.ResultDetail).ShouldBe((AppSetupStatus.Failed, AppSetupResultCodes.PackageScriptsNotRun, "PreDeploy.sh, postdeploy.ps1"));
        (await MadeAsync()).ShouldBe(new Made(0, 0, 0, 0), "nothing is made before somebody agrees");

        var agreed = await RunScriptedAsync(world, c => c.WithoutPackageScripts = true);

        agreed.Status.ShouldBe(AppSetupStatus.Waiting, agreed.ResultDetail);
        (await ReadAsync(r => r.QueryNoTracking<DeploymentActionProperty>(p => p.PropertyName == SpecialVariables.Action.PackageRunScripts).Select(p => p.PropertyValue).ToListAsync())).ShouldBe(["False"]);

        await EndTaskAsync((await StateAsync(agreed.Id)).Attempt.TaskId.Value, "Success");
        await RunQueuedAsync();

        var next = await RunScriptedAsync(world, c => (c.ProjectId, c.Version) = (agreed.ProjectId, "1.0.1"));

        next.Status.ShouldBe(AppSetupStatus.Waiting, next.ResultDetail);
        next.WithoutPackageScripts.ShouldBeFalse("it was not said again");
    }

    // The person is gone by then, so the run's second publish has to know their answer as the first did.
    [Theory]
    [InlineData("nothing")]
    [InlineData("the step runs them again")]
    [InlineData("the step runs them again and the release is gone")]
    public async Task APortRepair_KeepsTheAnswer_AndIsNotRefusedHalfway(string changedInBetween)
    {
        var world = await SetUpAsync();
        await PushAsync(world.SpaceId, AppPackage, "1.0.0", WithScripts("Dockerfile", "FROM busybox\nEXPOSE 8080\n"));
        var (_, first) = await PublishedAppRunAsync(c => c.WithoutPackageScripts = true, world);

        await FailAsync(first, ListensOn("3000"));
        if (changedInBetween != "nothing") await Run<IRepository>(r => r.ExecuteUpdateAsync<DeploymentActionProperty>(p => p.PropertyName == SpecialVariables.Action.PackageRunScripts, x => x.SetProperty(p => p.PropertyValue, "True"), CancellationToken.None));
        if (changedInBetween.EndsWith("gone")) await Run<IRepository>(r => r.ExecuteUpdateAsync<Release>(_ => true, x => x.SetProperty(p => p.Version, "0.0.1"), CancellationToken.None));
        await GoOnAsync();

        var second = await StateAsync(first.Run.Id);
        (second.Run.Status, second.Attempt.Number, second.Run.WithoutPackageScripts).ShouldBe((AppSetupStatus.Waiting, 2, true), $"{second.Run.ResultCode} {second.Run.ResultDetail}");
        (await InputAsync(second, PlanInputNames.ContainerPort)).ShouldBe("3000");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishingItDirectly_AsksTheSame(bool agreed)
    {
        var world = await SetUpWithScriptsAsync();
        var command = new PublishAppCommand { SpaceId = world.SpaceId, MachineId = world.MachineId, PackageId = ScriptedPackage, Version = "1.0.0", WithoutPackageScripts = agreed };

        Task<int> PublishAsync() => AsAsync(world.Owner, async mediator => (await mediator.SendAsync<PublishAppCommand, PublishAppResponse>(command)).Data.DeploymentId);

        if (agreed) (await PublishAsync()).ShouldBeGreaterThan(0);
        else (await Should.ThrowAsync<PackageScriptsNotRunException>(PublishAsync)).FileNames.ShouldBe("PreDeploy.sh, postdeploy.ps1");
    }

    // An older server beside this one writes its rows without the column.
    [Fact]
    public async Task ARunOfAnOlderServer_AgreedToNothing()
    {
        var isNullable = await Run<SquidDbContext, string>(db => db.Database.SqlQuery<string>($"SELECT is_nullable || ' ' || column_default AS \"Value\" FROM information_schema.columns WHERE table_name = 'app_setup_run' AND column_name = 'without_package_scripts'").SingleAsync());

        isNullable.ShouldBe("NO false");
    }
}
