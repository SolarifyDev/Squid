using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Apps.Exceptions;
using Squid.Core.Services.Apps.Setups;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Ephemeral;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Models.Publishing;
using Squid.Message.Commands.Apps;
using Squid.Message.Constants;
using Squid.Message.Enums.Apps;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Publishing;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.IntegrationTests.Services.Apps;

/// <summary>What was published as a version stays as it is. A run that has to publish the same files with something that release does not have publishes them as a version of their own, and only then.</summary>
public partial class AppSetupIntegrationTests
{
    private async Task<(World World, int ProjectId, int DeploymentId)> SetUpWithPublishedAppAsync()
    {
        var world = await SetUpWithAppAsync();
        var app = await PublishAppVersionAsync(world, world.Owner, "1.0.0", null);

        return (world, app.ProjectId, app.DeploymentId);
    }

    private async Task<AppSetupState> RunAgainAsync(World world, int projectId, string version = "1.0.0", List<AppVariableModel> variables = null, Person person = null, Action<StartAppSetupCommand> change = null)
    {
        var run = await StartAsync(world, person, c =>
        {
            (c.PackageId, c.ProjectId, c.Version, c.Variables) = (AppPackage, projectId, version, variables);
            change?.Invoke(c);
        });

        await RunQueuedAsync();

        return await StateAsync(run.Id);
    }

    private Task<List<string>> StepsReleasedAsync(int projectId, string version) => ReadAsync(async r =>
    {
        var release = await r.QueryNoTracking<ReleaseEntity>(x => x.ProjectId == projectId && x.Version == version).SingleAsync();
        var process = await Run<Squid.Core.Services.Deployments.Snapshots.IDeploymentSnapshotService, Squid.Message.Models.Deployments.Snapshots.DeploymentProcessSnapshotDto>(s => s.LoadProcessSnapshotAsync(release.ProjectDeploymentProcessSnapshotId, CancellationToken.None));

        return process.Data.StepSnapshots.SelectMany(s => s.ActionSnapshots).SelectMany(a => a.Properties.Select(p => $"{p.Key}={p.Value}")).ToList();
    });

    private async Task<List<string>> NamesOfVersionsAsync(string packageId = AppPackage) => (await VersionsAsync(packageId)).ConvertAll(p => p.Version);

    private int StoredFiles => Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories).Count();

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheFirstVariablesOfAnApp_ReachIt_WithoutAnotherUpload(bool givenNow)
    {
        var (world, projectId, _) = await SetUpWithPublishedAppAsync();
        var files = StoredFiles;

        // Not given now, they came with a later version, and the person goes back to the first.
        if (!givenNow)
        {
            await FinishAsync(await RunAgainAsync(world, projectId, "1.0.1", TheVariables()));
            await GoOnAsync();
        }

        var state = await RunAgainAsync(world, projectId, variables: givenNow ? TheVariables() : null);

        (state.Run.Status, state.Run.Version, state.Run.CopiedFrom).ShouldBe((AppSetupStatus.Waiting, "1.0.0.1", "1.0.0"), $"{state.Run.ResultCode} {state.Run.ResultDetail}");
        AppSetupProjection.Describe(state).CopiedFrom.ShouldBe("1.0.0");
        state.Attempts.Count.ShouldBe(1);
        (await VariablesOfTheAppAsync(projectId))["DATABASE_URL"].ShouldBe(Secret);
        (await StepsReleasedAsync(projectId, "1.0.0.1")).ShouldContain($"{SpecialVariables.Action.ScriptVariablesFilePrefix}={AppVariableNames.Prefix}");
        (await StepsReleasedAsync(projectId, "1.0.0")).ShouldNotContain(p => p.StartsWith(SpecialVariables.Action.ScriptVariablesFilePrefix));

        StoredFiles.ShouldBe(files);

        var versions = await VersionsAsync(AppPackage);
        var (original, copy) = (versions.Single(v => v.Version == "1.0.0"), versions.Single(v => v.Version == "1.0.0.1"));
        (copy.Source, copy.PublishedBy).ShouldBe((BuiltInPackageRecorder.CopySource, world.Owner.UserId));
        copy.PublishedDate.ShouldBeGreaterThan(original.PublishedDate);

        // Looked at one by one, so that a column added later is not left out of the copy.
        foreach (var property in typeof(BuiltInPackage).GetProperties().Where(p => p.Name is not (nameof(BuiltInPackage.Id) or nameof(BuiltInPackage.Version) or nameof(BuiltInPackage.Source) or nameof(BuiltInPackage.PublishedBy) or nameof(BuiltInPackage.PublishedDate))))
            property.GetValue(copy).ShouldBe(property.GetValue(original), property.Name);
    }

    private Task FinishAsync(AppSetupState state) => EndAsync(state, "Success", []);

    // Once its release has them, it is a version like any other.
    [Fact]
    public async Task PublishedOnceMore_TheCopyIsTheVersion()
    {
        var (world, projectId, _) = await SetUpWithPublishedAppAsync();
        await FinishAsync(await RunAgainAsync(world, projectId, variables: TheVariables()));
        await GoOnAsync();

        var again = await RunAgainAsync(world, projectId, "1.0.0.1");

        (again.Run.Status, again.Run.Version, again.Run.CopiedFrom).ShouldBe((AppSetupStatus.Waiting, "1.0.0.1", null));
        (await NamesOfVersionsAsync()).ShouldBe(["1.0.0", "1.0.1", "1.0.0.1"]);
    }

    // Squid would make its steps differently today. Nobody asked for that.
    [Fact]
    public async Task GoingBack_WhenNothingIsMissing_MakesNoCopy()
    {
        var (world, projectId, _) = await SetUpWithPublishedAppAsync();
        await FinishAsync(await RunAgainAsync(world, projectId, "1.0.1"));
        await GoOnAsync();
        await SqlAsync($"UPDATE project SET json = replace(replace(json, substring(json from '\"planHash\":\"([0-9a-f]+)\"'), 'older'), 'stepsHash', 'none') WHERE id = {projectId}");

        var back = await RunAgainAsync(world, projectId);

        (back.Run.Status, back.Run.Version, back.Run.CopiedFrom).ShouldBe((AppSetupStatus.Waiting, "1.0.0", null), $"{back.Run.ResultCode} {back.Run.ResultDetail}");
        (await CountAsync<ReleaseEntity>()).ShouldBe(2);
        (await NamesOfVersionsAsync()).Count.ShouldBe(2);
    }

    // The version was published with the steps that are to go (replace), or before they were changed (keep).
    [Theory]
    [InlineData(PublishStepsAnswers.Keep, false, true)]
    [InlineData(PublishStepsAnswers.Keep, true, false)]
    [InlineData(PublishStepsAnswers.Replace, true, true)]
    [InlineData(PublishStepsAnswers.Replace, false, false)]
    [InlineData(null, true, false)]
    [InlineData(null, false, false)]
    public async Task TheAnswerAboutChangedSteps_IsFollowed_ForAVersionThatWasPublishedWithOthers(string answer, bool publishedWithMine, bool copies)
    {
        var (world, projectId) = await SetUpWithChangedStepsAsync();
        var person = await ReaderOfStepsAsync(world);
        var version = publishedWithMine ? "1.0.1" : "1.0.0";
        if (publishedWithMine) await AsAsync(person, async mediator => (await mediator.SendAsync<PublishAppCommand, PublishAppResponse>(new PublishAppCommand { SpaceId = world.SpaceId, ProjectId = projectId, PackageId = PackageId, Version = version, Steps = PublishStepsAnswers.Keep })).Data);
        var sha = (await StepsAsync(world, projectId, person)).Sha256;

        var state = await RunAgainAsync(world, projectId, version, person: person, change: c => (c.PackageId, c.Steps, c.StepsSha256) = (PackageId, answer, sha));

        (state.Run.Status, state.Run.Version, state.Run.CopiedFrom).ShouldBe((AppSetupStatus.Waiting, copies ? $"{version}.1" : version, copies ? version : null), $"{state.Run.ResultCode} {state.Run.ResultDetail}");
        (await StepsReleasedAsync(projectId, state.Run.Version)).Any(p => p.Contains("echo mine")).ShouldBe(copies ? answer == PublishStepsAnswers.Keep : publishedWithMine);
        (await StepsReleasedAsync(projectId, version)).Any(p => p.Contains("echo mine")).ShouldBe(publishedWithMine, "what was published stays as it is");
    }

    // The question about the steps is asked before a copy is made, not of the copy.
    [Fact]
    public async Task ARunThatHasToAskFirst_LeavesNoCopy()
    {
        var (world, projectId, _) = await SetUpWithPublishedAppAsync();
        await ChangeTheScriptAsync(Mine);

        var state = await RunAgainAsync(world, projectId, variables: TheVariables());

        (state.Run.Status, state.Run.ResultCode, state.Run.Version).ShouldBe((AppSetupStatus.Failed, AppSetupResultCodes.StepsChangedByHand, "1.0.0"));
        (await NamesOfVersionsAsync()).Count.ShouldBe(2);
        (await VariablesOfTheAppAsync(projectId)).ShouldBeEmpty();
    }

    // Published again by the run itself, which was approved for so many publishes of this file: the copy has what was asked for by then.
    [Theory]
    [InlineData("variables")]
    [InlineData("replace")]
    public async Task ARunThatIsRepaired_MakesOneCopy(string asked)
    {
        var (world, projectId, _) = await SetUpWithPublishedAppAsync();
        var person = await ReaderOfStepsAsync(world);
        string sha = null;

        if (asked == "replace")
        {
            // Published with the steps somebody changed.
            await SqlAsync($"UPDATE project SET json = replace(replace(json, substring(json from '\"planHash\":\"([0-9a-f]+)\"'), 'older'), 'stepsHash', 'none') WHERE id = {projectId}");
            sha = (await StepsAsync(world, projectId, person)).Sha256;
        }

        var state = await RunAgainAsync(world, projectId, variables: asked == "variables" ? TheVariables() : null, person: asked == "variables" ? null : person, change: c =>
        {
            c.MachineId = world.MachineId;
            if (sha != null) (c.Steps, c.StepsSha256) = (PublishStepsAnswers.Replace, sha);
        });
        state.Run.CopiedFrom.ShouldBe("1.0.0", $"{state.Run.ResultCode} {state.Run.ResultDetail}");

        await FailAsync(state, ListensOn("3000"));
        await GoOnAsync();

        var after = await StateAsync(state.Run.Id);
        (after.Run.Status, after.Run.Version, after.Run.CopiedFrom, after.Attempts.Count).ShouldBe((AppSetupStatus.Waiting, "1.0.0.1", "1.0.0", 2), $"{after.Run.ResultCode} {after.Run.ResultDetail}");
        after.Run.MaxPublishes.ShouldBe(Setting.MaxPublishes);
        (await NamesOfVersionsAsync()).Count.ShouldBe(3);
    }

    [Theory]
    [InlineData("before the copy")]
    [InlineData("copy not committed")]
    [InlineData("deployment stored")]
    [InlineData("deployment made")]
    public async Task AServerThatStops_LeavesOneCopy_AndOnePublish(string at)
    {
        var (world, projectId, _) = await SetUpWithPublishedAppAsync();
        var before = await MadeAsync();
        var run = await StartAsync(world, change: c => (c.PackageId, c.ProjectId, c.Variables) = (AppPackage, projectId, TheVariables()));

        await RunQueuedUntilTheServerStopsAsync(at);
        (await NamesOfVersionsAsync()).Count.ShouldBe(at.Contains("copy") ? 2 : 3, "the copy and the run's new version are stored together, or neither is");
        (await StateAsync(run.Id)).Run.Version.ShouldBe(at.Contains("copy") ? "1.0.0" : "1.0.0.1");

        await AnotherServerGoesOnAsync();

        var after = await StateAsync(run.Id);
        (after.Run.Status, after.Run.Version, after.Run.CopiedFrom).ShouldBe((AppSetupStatus.Waiting, "1.0.0.1", "1.0.0"), $"{after.Run.ResultCode} {after.Run.ResultDetail}");
        (await NamesOfVersionsAsync()).ShouldBe(["1.0.0", "1.0.1", "1.0.0.1"]);
        (await MadeAsync()).ShouldBe(before with { Releases = before.Releases + 1, Deployments = before.Deployments + 1, Tasks = before.Tasks + 1 });
    }

    [Fact]
    public async Task ARunThatAnotherServerTook_StoresNoCopy()
    {
        var (world, projectId, _) = await SetUpWithPublishedAppAsync();
        Server.Meanwhile = ("before the copy", _ => SqlAsync($"UPDATE app_setup_run SET claim = claim + 1 WHERE status = 'Running'"));

        var state = await RunAgainAsync(world, projectId, variables: TheVariables());

        (state.Run.Version, state.Run.CopiedFrom).ShouldBe(("1.0.0", null));
        (await NamesOfVersionsAsync()).Count.ShouldBe(2);
    }

    // The run's own word on it, whoever sends the command twice.
    [Fact]
    public async Task ARun_MakesOneCopyAtMost()
    {
        var (world, projectId, _) = await SetUpWithPublishedAppAsync();
        var run = await StartAsync(world, change: c => (c.PackageId, c.ProjectId) = (AppPackage, projectId));
        await SqlAsync($"UPDATE app_setup_run SET status = 'Running', claim = 7 WHERE id = {run.Id}");
        var command = new CopyAppVersionCommand { SpaceId = world.SpaceId, ProjectId = projectId, Version = "1.0.0", RunId = run.Id, Claim = 7 };

        Task<string> CopyAsync() => AsAsync(world.Owner, async mediator => (await mediator.SendAsync<CopyAppVersionCommand, CopyAppVersionResponse>(command)).Data.Version);

        (await CopyAsync()).ShouldBe("1.0.0.1");
        (await CopyAsync()).ShouldBeNull();
        (await NamesOfVersionsAsync()).Count.ShouldBe(3);
    }

    [Theory]
    [InlineData("stored")]
    [InlineData("stored now")]
    [InlineData("released")]
    public async Task ANameThatIsTaken_IsLeftToWhoHasIt(string by)
    {
        var (world, projectId, _) = await SetUpWithPublishedAppAsync();

        Task TakeAsync() => PushAsync(world.SpaceId, AppPackage, "1.0.0.1", Zip(("Dockerfile", "FROM scratch\n")));

        if (by == "stored") await TakeAsync();
        if (by == "stored now") Server.Meanwhile = ("copy not committed", _ => TakeAsync());
        if (by == "released") await SqlAsync($"INSERT INTO release (version, created_date, last_modified_date, created_by, last_modified_by, project_id, channel_id, space_id, project_deployment_process_snapshot_id, project_variable_set_snapshot_id) SELECT '1.0.0.1', created_date, last_modified_date, created_by, last_modified_by, project_id, channel_id, space_id, project_deployment_process_snapshot_id, project_variable_set_snapshot_id FROM release WHERE version = '1.0.0'");

        var state = await RunAgainAsync(world, projectId, variables: TheVariables());

        (state.Run.Status, state.Run.Version, state.Run.CopiedFrom).ShouldBe((AppSetupStatus.Waiting, "1.0.0.2", "1.0.0"), $"{state.Run.ResultCode} {state.Run.ResultDetail}");
    }

    [Fact]
    public async Task SomebodyWhoPublishedMeanwhile_GoesFirst_AndNoCopyIsMade()
    {
        var (world, projectId, _) = await SetUpWithPublishedAppAsync();
        Server.Meanwhile = ("publish counted", _ => PublishAppVersionAsync(world, world.Owner, "1.0.1", projectId));

        var state = await RunAgainAsync(world, projectId, variables: TheVariables());

        (state.Run.Status, state.Run.ResultCode, state.Run.ResultDetail).ShouldBe((AppSetupStatus.Failed, AppSetupResultCodes.Superseded, "1.0.1"));
        (await NamesOfVersionsAsync()).Count.ShouldBe(2);
    }

    // Whoever names the version gets that one or an answer.
    [Fact]
    public async Task ADirectPublish_IsRefused_AndSaysWhatIsMissing()
    {
        var (world, projectId, _) = await SetUpWithPublishedAppAsync();

        var refused = await Should.ThrowAsync<ReleaseWithoutSettingsException>(() => AsAsync(world.Owner, async mediator => (await mediator.SendAsync<PublishAppCommand, PublishAppResponse>(new PublishAppCommand { SpaceId = world.SpaceId, ProjectId = projectId, PackageId = AppPackage, Version = "1.0.0", Variables = TheVariables() })).Data));

        (refused.Missing, refused.Input).ShouldBe((ReleaseSettings.Variables, "variables"));
        refused.Message.ShouldBe("The input 'variables' is missing or invalid: version 1.0.0 was first published when the app had no variables, so it would start without them. Upload the app again as a new version");
        (await NamesOfVersionsAsync()).Count.ShouldBe(2);
        (await VariablesOfTheAppAsync(projectId)).ShouldBeEmpty();
    }

    // A new version could start what somebody else deploys, so it is refused as an upload would be.
    [Fact]
    public async Task APackageThatIsUsedElsewhere_GetsNoCopy()
    {
        var (world, projectId, _) = await SetUpWithPublishedAppAsync();
        await SqlAsync($"UPDATE project SET name = 'First shop' WHERE id = {projectId}");
        var other = await PublishDirectlyAsync(world, world.Owner, "1.0.0");
        await SqlAsync($"UPDATE deployment_action_property SET property_value = {AppPackage} WHERE property_name = {SpecialVariables.Action.PackageId} AND property_value = {PackageId}");
        other.ProjectId.ShouldNotBe(projectId);

        var state = await RunAgainAsync(world, projectId, variables: TheVariables());

        (state.Run.Status, state.Run.ResultCode, state.Run.Version).ShouldBe((AppSetupStatus.Failed, AppSetupResultCodes.Refused, "1.0.0"));
        state.Run.ResultDetail.ShouldBe(new AppUploadRefusedException("First shop", AppUploadRefusals.UsedElsewhere).Message);
        (await NamesOfVersionsAsync()).Count.ShouldBe(2);
    }

    [Theory]
    [InlineData("file removed", typeof(BuiltInPackageNoLongerStoredException))]
    [InlineData("other file", typeof(PublishPackageReplacedException))]
    [InlineData("deleted", typeof(BuiltInPackageNotFoundException))]
    public async Task AFileThatIsNotThereAnyMore_IsNotCopied(string how, Type refusal)
    {
        var (world, projectId, _) = await SetUpWithPublishedAppAsync();
        var sha = (await VersionsAsync(AppPackage)).Single(v => v.Version == "1.0.0").Sha256;

        if (how == "file removed") await SqlAsync($"UPDATE builtin_package SET blob_deleted_date = now() WHERE version = '1.0.0'");
        if (how == "other file") sha = new string('a', 64);
        if (how == "deleted") await SqlAsync($"DELETE FROM builtin_package WHERE version = '1.0.0' AND package_id = {AppPackage}");

        var command = new CopyAppVersionCommand { SpaceId = world.SpaceId, ProjectId = projectId, Version = "1.0.0", PackageSha256 = sha, RunId = 1, Claim = 1 };

        (await Record.ExceptionAsync(() => AsAsync(world.Owner, mediator => mediator.SendAsync<CopyAppVersionCommand, CopyAppVersionResponse>(command)))).ShouldBeOfType(refusal);
        (await NamesOfVersionsAsync()).ShouldNotContain("1.0.0.1");
    }

    // Uploaded to be deleted once it is deployed. The clean-up after the first deployment comes while the copy is made, and must leave the file to it; the one after the copy's takes it.
    [Fact]
    public async Task AFileThatWasToBeDeletedOnceDeployed_StaysForTheCopy_AndGoesAfterIt()
    {
        var (world, projectId, deploymentId) = await SetUpWithPublishedAppAsync();
        await SqlAsync($"UPDATE builtin_package SET delete_after_deploy = true WHERE package_id = {AppPackage} AND version = '1.0.0'");
        await SqlAsync($"UPDATE server_task SET state = 'Success'");
        var files = StoredFiles;
        Task<int> cleaning = null;

        Task<int> CleanAsync(int deployment) => Run<IBuiltInEphemeralPackageService, int>(s => s.ReleaseAfterDeploymentAsync(deployment, CancellationToken.None));

        Server.Meanwhile = ("copy not committed", async _ =>
        {
            using (ExecutionContext.SuppressFlow()) cleaning = Task.Run(() => CleanAsync(deploymentId));
            await Task.WhenAny(cleaning, Task.Delay(TimeSpan.FromSeconds(2)));
            cleaning.IsCompleted.ShouldBeFalse("the clean-up waits for the copy, which holds the file's lock");
        });

        var state = await RunAgainAsync(world, projectId, variables: TheVariables());
        (await cleaning).ShouldBe(1);
        state.Run.Version.ShouldBe("1.0.0.1", $"{state.Run.ResultCode} {state.Run.ResultDetail}");
        StoredFiles.ShouldBe(files);

        await SqlAsync($"UPDATE server_task SET state = 'Success'");
        (await CleanAsync(state.Attempt.DeploymentId.Value)).ShouldBe(1);
        StoredFiles.ShouldBe(files - 1);
    }

    [Fact]
    public Task AnAppFromARepository_GetsItsFirstVariables_WithoutANewCommit() => WithRepositoryAsync(async (server, repository) =>
    {
        repository.Commit("a dockerfile", ("web/Dockerfile", "FROM busybox\nEXPOSE 8080\n"));
        var world = await SetUpAsync();
        var person = await AddPersonAsync(world.SpaceId, WhoMayAlsoPush);
        var first = await StartFromAsync(world, person, PageOf(server));
        await RunQueuedAsync();
        var published = await StateAsync(first.Id);
        await FinishAsync(published);
        await GoOnAsync();

        var again = await StartAsync(world, person, c => (c.PackageId, c.Version, c.SourceAddress, c.ProjectId, c.MachineId, c.Variables) = (null, null, PageOf(server), published.Run.ProjectId, null, TheVariables()));
        await RunQueuedAsync();

        var state = await StateAsync(again.Id);
        (state.Run.Status, state.Run.Version, state.Run.CopiedFrom).ShouldBe((AppSetupStatus.Waiting, $"{published.Run.Version}.1", published.Run.Version), $"{state.Run.ResultCode} {state.Run.ResultDetail}");
        var versions = await VersionsAsync("shop");
        versions.Count.ShouldBe(2);
        versions[1].Origin.ShouldBe(versions[0].Origin);
    });

    [Fact]
    public async Task ARunOfAnOlderServer_IsNoCopy()
    {
        (await Run<SquidDbContext, List<string>>(db => db.Database.SqlQuery<string>($"SELECT is_nullable || ' ' || data_type || COALESCE(column_default, '') AS \"Value\" FROM information_schema.columns WHERE table_name = 'app_setup_run' AND column_name = 'copied_from'").ToListAsync())).ShouldBe(["YES text"]);
    }
}
