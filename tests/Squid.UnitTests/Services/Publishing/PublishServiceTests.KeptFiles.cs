using System.Linq;
using Squid.Core.Persistence.Entities.Apps;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.ServerVolumes;
using Squid.Message.Commands.Publishing;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Snapshots;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Publishing;

public partial class PublishServiceTests
{
    private const string KeepVariable = "Squid.Publish.Input.keepFolder";

    private void Keeps(params (int Environment, string Folder)[] stored) => _data.Setup(d => d.FindEnvironmentVariableValuesAsync(71, KeepVariable, It.IsAny<CancellationToken>())).ReturnsAsync(stored.ToDictionary(s => s.Environment, s => s.Folder));

    // Files are kept on one server, and the other tests have two.
    private PublishPackageCommand Keeping(string folder, string recipe = null)
    {
        var command = Command(recipe);
        _targets = [Server(1)];

        if (folder != null) command.Inputs["keepFolder"] = folder;

        return command;
    }

    // As a person: what somebody else may not do has a test of its own.
    private void GivenAnAppThatKeeps(params (int Environment, string Folder)[] stored)
    {
        StoredPackage(DockerfileOnly());
        GivenTheApp();
        _person.Setup(p => p.IsThere).Returns(true);
        Keeps(stored);
    }

    private static bool PassesTheFolder(PlanApplication application) => application.Plan.Steps[^1].Actions[0].Properties[SpecialVariables.Action.ScriptBody].Contains(KeepVariable, StringComparison.Ordinal);

    // given, stored for this environment (5) and for another → the value kept for this one (null: nobody said), and whether the script knows about files
    [Theory]
    [InlineData(null, null, null, null, false)]
    [InlineData("", null, null, "", false)]
    [InlineData("/data", null, null, "/data", true)]
    [InlineData(null, "/data", null, "/data", true)]
    [InlineData("/other", "/data", null, "/other", true)]
    [InlineData("", "/data", null, "", false)]
    [InlineData(" ", "/data", null, "", false)]
    [InlineData(null, null, "/data", null, true)]
    [InlineData("", "/data", "/data", "", true)]
    [InlineData(null, "", null, "", false)]
    public async Task TheFolder_IsRemembered_AndOnlyAnEmptyOneStopsKeepingIt(string given, string here, string elsewhere, string kept, bool known)
    {
        GivenAnAppThatKeeps(new (int, string)[] { (5, here), (6, elsewhere) }.Where(s => s.Item2 != null).ToArray());

        await Service().PublishAsync(Keeping(given), CancellationToken.None);

        _applications.Single().InputValues.GetValueOrDefault("keepFolder").ShouldBe(kept);
        PassesTheFolder(_applications.Single()).ShouldBe(known);
    }

    [Fact]
    public async Task ANewApp_CanKeepAFolderFromItsFirstVersion()
    {
        StoredPackage(DockerfileOnly());

        await Service().PublishAsync(Keeping("/data/"), CancellationToken.None);

        _applications.Single().InputValues["keepFolder"].ShouldBe("/data");
    }

    private static Machine Server(int id) => new() { Id = id, Name = $"web-0{id}", SpaceId = SpaceId };

    [Theory]
    [InlineData("/data", null, true)]
    [InlineData(null, "/data", true)]     // a second server got the role since
    [InlineData("", "/data", false)]
    [InlineData(null, null, false)]
    public async Task OnSeveralServers_NoFolderIsKept_AsEachWouldHaveFilesOfItsOwn(string given, string stored, bool refused)
    {
        GivenAnAppThatKeeps(stored == null ? [] : [(5, stored)]);
        PreviewsAsANewProject();
        var command = Keeping(given);
        _targets = [Server(2), Server(1), new Machine { Id = 3, Name = "elsewhere", SpaceId = SpaceId + 1 }];

        foreach (var act in new Func<Task>[] { () => Service().PublishAsync(command, CancellationToken.None), () => Service().PreviewAsync(command, CancellationToken.None) })
        {
            var thrown = await Record.ExceptionAsync(act);

            if (!refused) thrown.ShouldBeNull();
            else thrown.ShouldBeOfType<RecipeInputInvalidException>().ShouldSatisfyAllConditions(r => r.Input.ShouldBe("keepFolder"), r => r.Reason.ShouldContain("2 servers (web-01, web-02)"));
        }
    }

    // The page chose the server of the app; others may have the same role.
    [Fact]
    public async Task AnAppPlacedOnOneServer_CanKeepAFolder_WhoeverElseHasItsRole()
    {
        GivenAnAppThatKeeps();
        var command = Keeping("/data");
        _targets = [Server(1), Server(2)];

        await Service().PublishAsync(command, new PublishPlacement([2]), CancellationToken.None);

        _applications.Single().InputValues["keepFolder"].ShouldBe("/data");
    }

    [Theory]
    [InlineData(null, null, null, null)]
    [InlineData("/data", null, "/data", null)]
    [InlineData(null, "/data", "/data", "/data")]
    [InlineData("/data", "/old", "/data", "/old")]
    [InlineData("", "/old", null, "/old")]
    [InlineData(null, "", null, null)]     // it stopped long ago
    public async Task ThePreview_SaysWhichFilesAreKept_AndWhichWereUntilNow(string given, string stored, string folder, string before)
    {
        GivenAnAppThatKeeps(stored == null ? [] : [(5, stored)]);
        PreviewsAsANewProject();

        var kept = (await Service().PreviewAsync(Keeping(given), CancellationToken.None)).KeptFiles;

        (kept?.Folder, kept?.FolderBefore, kept?.LimitMegabytes).ShouldBe((folder, before, folder == null && before == null ? null : 1024));
    }

    private readonly Mock<IServerVolumeStore> _volumes = new();

    private void PreviewsAsTheApp() => _applier.Setup(a => a.PreviewAsync(It.IsAny<PlanApplication>(), It.IsAny<CancellationToken>())).ReturnsAsync((PlanApplication a, CancellationToken _) => new PlanApplicationPreview { ProjectId = 70, ProjectName = a.ProjectName, LifecycleId = 22, Process = PublishProcessChange.Rebuild, Plan = a.Plan });

    private void WritesFiles()
    {
        var facts = DockerfileOnly();
        facts.Findings = [new PackageFinding { Key = PackageFindingKeys.WritesFiles, Value = "/data", Source = new PackageFindingSource { File = "Dockerfile", Line = 3 } }];

        StoredPackage(facts);
    }

    [Theory]
    [InlineData(9, 5, "/data", true)]
    [InlineData(1, 5, "/data", false)]     // on the target
    [InlineData(9, 6, "/data", false)]     // of another environment
    [InlineData(9, 5, "/other", false)]
    public async Task ThePreview_NamesTheServerThatHasTheFiles_WhenTheTargetHasNone(int machine, int environment, string folder, bool isSaid)
    {
        GivenAnAppThatKeeps((5, "/data"));
        PreviewsAsTheApp();
        _volumes.Setup(v => v.FindFilesAsync(70, It.IsAny<CancellationToken>())).ReturnsAsync([new ServerVolume { MachineId = machine, MachineName = "office", EnvironmentId = environment, Folder = folder, Volume = "v" }]);

        (await Service().PreviewAsync(Keeping(null), CancellationToken.None)).KeptFiles.OnlyOnServers.ShouldBe(isSaid ? ["office"] : null);
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData(null, "", false)]          // a person said no before
    [InlineData(null, "/data", false)]
    [InlineData("", null, false)]
    [InlineData("/data", null, false)]
    public async Task ThePreviewOfAnAppThatIsOnline_AsksAboutFilesItWrites_UntilSomebodyAnswered(string given, string stored, bool isAsked)
    {
        GivenAnAppThatKeeps(stored == null ? [] : [(5, stored)]);
        PreviewsAsTheApp();
        WritesFiles();

        var written = (await Service().PreviewAsync(Keeping(given), CancellationToken.None)).KeptFiles?.Written;

        (written?.File, written?.Folders.Single()).ShouldBe(isAsked ? ("Dockerfile", "/data") : (null, null));
    }

    [Fact]
    public async Task TheSameInputWrittenTwice_IsNoError_AsItAlwaysWas()
    {
        StoredPackage(DockerfileOnly());
        var command = Command();
        command.Inputs["HOSTPORT"] = "9999";

        await Service().PublishAsync(command, CancellationToken.None);

        _applications.Single().InputValues["hostPort"].ShouldBe("8080");
    }

    [Theory]
    [InlineData("/data", null, "static-site")]
    [InlineData(null, "/data", "static-site")]
    [InlineData("/data", null, "kubernetes-containers")]
    [InlineData(null, "/data", "kubernetes-containers")]
    public async Task ARecipeThatCannotKeepFiles_IsRefused_AndNeverLosesThemSilently(string given, string stored, string recipe)
    {
        StoredPackage(StaticAndDockerfile());
        GivenTheApp();
        if (stored != null) Keeps((5, stored));

        var refused = await Should.ThrowAsync<RecipeInputInvalidException>(() => Service().PublishAsync(Keeping(given, recipe), CancellationToken.None));

        (refused.Input, refused.Reason.Contains(recipe, StringComparison.Ordinal)).ShouldBe(("keepFolder", true));
        (await Should.ThrowAsync<RecipeInputInvalidException>(() => Service().PreviewAsync(Keeping(given, recipe), CancellationToken.None))).Message.ShouldBe(refused.Message);
        _applications.ShouldBeEmpty();
    }

    [Fact]
    public async Task ARecipeThatCannotKeepFiles_IsFine_OnceTheyAreNoLongerKept()
    {
        StoredPackage(StaticAndDockerfile());
        GivenTheApp();
        Keeps((5, "/data"));
        _person.Setup(p => p.IsThere).Returns(true);

        await Service().PublishAsync(Keeping("", "static-site"), CancellationToken.None);

        _applications.Single().RecipeKind.ShouldBe("static-site");
    }

    [Fact]
    public async Task AnAppOfSeveralParts_CannotKeepAFolderYet()
    {
        GivenAnApp([Api, Worker]);

        var command = WithParts([Api, Worker]);
        command.Inputs["keepFolder"] = "/data";

        (await Should.ThrowAsync<RecipeInputInvalidException>(() => Service().PublishAsync(command, CancellationToken.None))).Input.ShouldBe("keepFolder");
    }

    // what is asked for, what is stored, whether the release's script knows of the folder → refused
    [Theory]
    [InlineData(null, "/data", false, true)]
    [InlineData("/data", null, false, true)]
    [InlineData(null, "/data", true, false)]
    [InlineData("", "/data", false, false)]
    [InlineData(null, null, false, false)]
    public async Task AVersionFromBeforeTheFolderWasKept_IsRefused_SoItNeverStartsWithoutTheFiles(string given, string stored, bool released, bool refused)
    {
        GivenARelease(passesVariables: false);
        StoredPackage(DockerfileOnly());
        _person.Setup(p => p.IsThere).Returns(true);
        if (stored != null) Keeps((5, stored));
        if (released) GivenTheReleaseRuns($"read #{{{KeepVariable}}}");

        var thrown = await Record.ExceptionAsync(() => Service().PublishAsync(Keeping(given), CancellationToken.None));

        if (!refused) thrown.ShouldBeNull();
        else thrown.ShouldBeOfType<ReleaseWithoutSettingsException>().ShouldSatisfyAllConditions(r => r.Missing.ShouldBe("files"), r => r.Input.ShouldBe("keepFolder"), r => r.Reason.ShouldContain("as a new version"));
    }

    // Its snapshot can still name the folder of then.
    [Theory]
    [InlineData("/data", true)]
    [InlineData("", true)]
    [InlineData(null, false)]
    public async Task ARelease_GetsTheFolderOfToday(string stored, bool refreshed)
    {
        GivenARelease(passesVariables: false);
        StoredPackage(DockerfileOnly());
        GivenTheReleaseRuns($"read #{{{KeepVariable}}}");
        if (stored != null) Keeps((5, stored));

        await Service().PublishAsync(Keeping(null), CancellationToken.None);

        SnapshotRefreshed(refreshed ? Times.Once() : Times.Never());
    }

    // before, asked, whether a person is there → refused
    [Theory]
    [InlineData("/data", "/other", false, true)]
    [InlineData("/data", "", false, true)]
    [InlineData("/data", " ", false, true)]
    [InlineData("/data", "/other", true, false)]
    [InlineData("/data", "", true, false)]
    [InlineData("/data", "/data/", false, false)]
    [InlineData("/data", null, false, false)]
    [InlineData("", "/data", false, false)]
    [InlineData(null, "/data", false, false)]
    public async Task GivingUpOrChangingTheFolder_IsAPersonsDecision(string before, string asked, bool isPerson, bool refused)
    {
        GivenAnAppThatKeeps(before == null ? [] : [(5, before)]);
        _person.Setup(p => p.IsThere).Returns(isPerson);

        var thrown = await Record.ExceptionAsync(() => Service().PublishAsync(Keeping(asked), CancellationToken.None));

        if (refused) thrown.ShouldBeOfType<RecipeInputInvalidException>().ShouldSatisfyAllConditions(r => r.Input.ShouldBe("keepFolder"), r => r.Reason.ShouldContain("Only a person"), _ => _applications.ShouldBeEmpty());
        else thrown.ShouldBeNull();

        PreviewsAsANewProject();
        await Should.NotThrowAsync(() => Service().PreviewAsync(Keeping(asked), CancellationToken.None));
    }

    // what is asked for, what is kept already, whether the changed script knows of the folder → refused
    [Theory]
    [InlineData("/data", null, false, true)]
    [InlineData(null, "/data", false, true)]
    [InlineData(null, "/data", true, false)]
    [InlineData("", "/data", false, false)]
    public async Task StepsChangedByHand_ThatLeaveTheFilesBehind_AreRefusedBeforeAnythingIsStored(string asked, string kept, bool knows, bool refused)
    {
        GivenAnAppOf1917(p => p.StepSnapshots[1].ActionSnapshots[0].Properties[BuildScript] += knows ? $"\nread #{{{KeepVariable}}}" : "\necho mine");
        _person.Setup(p => p.IsThere).Returns(true);
        if (kept != null) Keeps((5, kept));
        _data.Setup(d => d.FindEnvironmentVariableValueAsync(71, KeepVariable, 5, It.IsAny<CancellationToken>())).ReturnsAsync(kept);
        _targets = [Server(1)];
        var command = Answer("keep");
        if (asked != null) command.Inputs["keepFolder"] = asked;

        var thrown = await Record.ExceptionAsync(() => Service().PublishAsync(command, CancellationToken.None));

        if (!refused) { thrown.ShouldBeNull(); return; }

        thrown.ShouldBeOfType<RecipeInputInvalidException>().ShouldSatisfyAllConditions(r => r.Input.ShouldBe("keepFolder"), r => r.Reason.ShouldContain("steps were changed by hand and do not take along the files in '/data'"));
        _applications.ShouldBeEmpty();
        _releaseCommands.ShouldBeEmpty();
    }

    private void GivenTheReleaseRuns(string script)
    {
        var action = new DeploymentActionSnapshotDataDto { Properties = { [SpecialVariables.Action.ScriptBody] = script } };

        _snapshots.Setup(s => s.LoadProcessSnapshotAsync(ProcessSnapshotId, It.IsAny<CancellationToken>())).ReturnsAsync(new DeploymentProcessSnapshotDto { Data = new DeploymentProcessSnapshotDataDto { StepSnapshots = [new DeploymentStepSnapshotDataDto { ActionSnapshots = [action] }] } });
    }
}
