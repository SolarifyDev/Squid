using System.Linq;
using System.Text.Json;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Services.Plans.Previewers.Publishing;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Parts;
using Squid.Message.Commands.Publishing;
using Squid.Message.Enums;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Plans;
using Squid.Message.Models.Publishing;

namespace Squid.UnitTests.Services.Plans.Previewers;

/// <summary>
/// The publish previewer: what the publish service describes becomes the rich content and the lines a person confirms; each refusal publishing makes before it
/// writes is a blocker under a stable code; anything else is a failure of the preview, left to the plan service (which blocks with PreviewFailed and logs it).
/// </summary>
public class PublishPackagePreviewerTests
{
    private readonly Mock<IPublishService> _publishing = new();

    [Fact]
    public async Task APreview_IsTheRichContent_AndTheLinesAPersonConfirms()
    {
        var command = new PublishPackageCommand { PackageId = "Acme.Web", Version = "1.2.3" };
        var preview = new PlanOperationPreviewDto();

        _publishing.Setup(p => p.PreviewAsync(command, It.IsAny<CancellationToken>())).ReturnsAsync(Sample());

        var environments = await new PublishPackagePreviewer(_publishing.Object).PreviewAsync(command, preview, CancellationToken.None);

        environments.ShouldBeEmpty("its environment is a declared target");
        preview.Blockers.ShouldBeEmpty();
        preview.Rich!.Value.GetProperty("process").GetString().ShouldBe("Create", "enums are names for an agent");
        preview.Rich!.Value.GetProperty("steps")[1].GetProperty("actionTypeName").GetString().ShouldBe("Run a Script");
        preview.Details.ShouldBe(SampleDetails);
    }

    // What a person approves has to say that something is lost.
    [Theory]
    [InlineData("keep", "The steps Squid made for this app were changed by hand and stay as they are, for the later versions too")]
    [InlineData("replace", "The steps Deploy package, Build and run were changed by hand. Squid makes them again and what was changed is lost")]
    public void TheDetails_SayWhatBecomesOfChangedSteps(string answer, string line)
    {
        var publish = Sample();
        publish.ChangedSteps = new PublishPreviewChangedStepsDto { Names = ["Deploy package", "Build and run"], Answer = answer };

        PublishPackagePreviewer.DetailsOf(publish).ShouldContain(line);
    }

    [Fact]
    public void TheDetailsOfAnExistingProjectAndRelease_SayTheyAreUsed()
    {
        var publish = Sample();

        publish.Project = new PublishPreviewProjectDto { Id = 12, Name = "Acme.Web" };
        publish.Process = PublishProcessChange.Keep;
        publish.Release = new PublishPreviewReleaseDto { Id = 40, Version = "1.2.3", RefreshesVariables = true, Steps = ["Deploy package", "Notify (skipped: not here)"] };

        var details = PublishPackagePreviewer.DetailsOf(publish).ToList();

        details.ShouldContain("Use project \"Acme.Web\" (#12)");
        details.ShouldContain("Keep the process as it is, 2 steps:");
        details.ShouldContain("Use release 1.2.3 (#40): it deploys the process it was saved with: Deploy package, Notify (skipped: not here)");
        details.ShouldContain("Refresh release 1.2.3's variable snapshot");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheDetails_SayWhenThePackagesOwnDockerfileIsNotUsed_AndHowToChangeThat(bool left)
    {
        var publish = Sample();

        publish.Build = new BuildDescription { LeavesOwnDockerfile = left };

        PublishPackagePreviewer.DetailsOf(publish).Count(l => l.Contains("own Dockerfile is not used") && l.Contains("\"recipe: dockerfile\" in squid.yaml")).ShouldBe(left ? 1 : 0);
    }

    [Theory]
    [InlineData(null, null, "")]
    [InlineData("/data", null, "copy no-backup")]
    [InlineData("/data", "/data", "copy no-backup")]
    [InlineData("/data", "/old", "copy no-backup left")]
    [InlineData(null, "/old", "left")]
    public void TheDetails_SayWhatBecomesOfTheKeptFiles(string folder, string before, string expected)
    {
        var publish = Sample();
        if (folder != null || before != null) publish.KeptFiles = new PublishPreviewKeptFilesDto { Folder = folder, FolderBefore = before, LimitMegabytes = 1024 };

        var details = PublishPackagePreviewer.DetailsOf(publish).ToList();
        var said = new List<string>();
        if (details.Any(l => l.StartsWith("The new version gets a copy of the files in /data, made while the app is offline. With more than 1024 MB"))) said.Add("copy");
        if (details.Any(l => l.Contains("does not bring earlier files back. This is no backup"))) said.Add("no-backup");
        if (details.Contains("The files kept in /old until now stay on the server, but the app no longer has them")) said.Add("left");

        string.Join(' ', said).ShouldBe(expected);
    }

    [Fact]
    public void TheDetails_SayWhereTheFilesAre_AndThatNobodyKeepsThoseTheAppWrites()
    {
        var publish = Sample();
        publish.KeptFiles = new PublishPreviewKeptFilesDto { OnlyOnServers = ["office"], Written = new PublishPreviewWrittenFilesDto { File = "Dockerfile", Folders = ["/data"] } };

        var details = PublishPackagePreviewer.DetailsOf(publish).ToList();

        details.ShouldContain(l => l.Contains("files are on office and on none of the targets, so the deployment will stop there"));
        details.ShouldContain(l => l.Contains("write files while it runs (Dockerfile: /data)") && l.Contains("inputs.keepFolder"));
    }

    [Fact]
    public void TheDetails_SayWhatBecomesOfTheDatabase()
    {
        string Said(PublishPreviewDatabaseDto database)
        {
            var publish = Sample();
            publish.Database = database;

            return string.Join('\n', PublishPackagePreviewer.DetailsOf(publish).Except(PublishPackagePreviewer.DetailsOf(Sample())));
        }

        Said(new() { Kind = "postgresql", Variables = ["DATABASE_URL"] }).ShouldSatisfyAllConditions(s => s.ShouldContain("Make a postgresql database"), s => s.ShouldContain("finds it with DATABASE_URL"), s => s.ShouldContain("This is no backup"));
        Said(new() { Kind = "postgresql", KindBefore = "postgresql", Variables = ["DATABASE_URL"], Migrations = "prisma", OnlyOnServer = "office" }).ShouldSatisfyAllConditions(s => s.ShouldContain("Keep a postgresql database"), s => s.ShouldContain("changes its tables with prisma"), s => s.ShouldContain("before the new version replaces the running one"), s => s.ShouldContain("on office and on none of the targets"));
        Said(new() { KindBefore = "postgresql" }).ShouldBe("The app no longer gets its postgresql database. The data stays on the server");
        Said(new() { Needed = new() { Kind = "postgresql", File = "package.json", Variable = "DATABASE_URL" } }).ShouldSatisfyAllConditions(s => s.ShouldContain("(package.json)"), s => s.ShouldContain("inputs.database = postgresql"));
    }

    [Fact]
    public void TheDetails_NameEachOfTheAppsVariables_AndWhatHappensToIt()
    {
        var publish = Sample();

        publish.Variables = [Variable("DATABASE_URL", AppVariableChange.Set, true), Variable("NODE_ENV", AppVariableChange.Set, false), Variable("SECRET_KEY", AppVariableChange.Generate, true), Variable("OLD", AppVariableChange.Remove, true), Variable("SAME", AppVariableChange.Keep, false)];

        PublishPackagePreviewer.DetailsOf(publish).Where(l => l.Contains("variable")).ShouldBe(["Set the app's variable DATABASE_URL (a secret) for Production", "Set the app's variable NODE_ENV for Production", "Make a random value for the app's variable SECRET_KEY (a secret) for Production", "Remove the app's variable OLD (a secret) for Production", "Keep the app's variable SAME for Production"]);
    }

    [Fact]
    public void AVariableThatIsAlsoOnTheVariablesPage_IsSaid()
    {
        var publish = Sample();
        var both = Variable("A", AppVariableChange.Set, false);

        both.AlsoOnVariablesPage = true;
        publish.Variables = [both];

        PublishPackagePreviewer.DetailsOf(publish).ShouldContain("Set the app's variable A for Production. The project's Variables page also has one by this name, which stays as it is. If that one is for certain targets, roles, steps or several environments, the app may get it instead");
    }

    [Fact]
    public void TheDetails_SayWhatBecomesOfEachPart()
    {
        LinesOf(new AppPart { Name = "api", Dockerfile = "api/Dockerfile", Port = 8080, Public = true }, new AppPart { Name = "api", Dockerfile = "api/Dockerfile", Port = 8080, Public = true }).ShouldBe("Keep the part api, dockerfile=api/Dockerfile, port=8080, public=yes");
        LinesOf(null, new AppPart { Name = "worker", Command = "work\nmore" }).ShouldBe("Add the part worker, command=work\\u000Amore");
        LinesOf(new AppPart { Name = "worker", Command = "work" }, new AppPart { Name = "worker", Command = "work --all", Stage = "jobs" }).ShouldBe("Change the part worker: stage from not set to \"jobs\"; command from \"work\" to \"work --all\"");
        LinesOf(new AppPart { Name = "old", Command = "work" }, null).ShouldBe("Take away the part old");
    }

    public static TheoryData<string> PartSettings() => new(typeof(AppPart).GetProperties().Select(p => p.Name).Where(n => n != nameof(AppPart.Name)));

    // Over all there are: a setting added later that whoever approves would not read fails here.
    [Theory]
    [MemberData(nameof(PartSettings))]
    public void EverySettingOfAPart_IsRead_WhenItIsNewKeptOrChanged(string setting)
    {
        var name = System.Text.Json.JsonNamingPolicy.CamelCase.ConvertName(setting);
        var (one, first) = PartWith(setting, 1);
        var (two, second) = PartWith(setting, 2);

        LinesOf(null, one).ShouldBe($"Add the part api, {name}={first}");
        LinesOf(one, one with { }).ShouldBe($"Keep the part api, {name}={first}");
        LinesOf(new AppPart { Name = "api" }, one).ShouldBe($"Change the part api: {name} from not set to \"{first}\"");
        LinesOf(one, new AppPart { Name = "api" }).ShouldBe($"Change the part api: {name} from \"{first}\" to not set");

        if (second != null) LinesOf(one, two).ShouldBe($"Change the part api: {name} from \"{first}\" to \"{second}\"");
    }

    // As long as each may be: its end must not be approved unseen.
    [Theory]
    [MemberData(nameof(PartSettings))]
    public void NoSettingOfAPart_IsCutShort(string setting)
    {
        var property = typeof(AppPart).GetProperty(setting);
        if (property.PropertyType != typeof(string)) return;

        var part = new AppPart { Name = "api" };
        property.SetValue(part, new string('x', 250) + "end");

        LinesOf(null, part).ShouldEndWith("xend");
        LinesOf(new AppPart { Name = "api" }, part).ShouldEndWith("xend\"");
    }

    private static (AppPart Part, string Shown) PartWith(string setting, int number)
    {
        var part = new AppPart { Name = "api" };
        var property = typeof(AppPart).GetProperty(setting);
        object value = property.PropertyType == typeof(string) ? $"value-{number}" : property.PropertyType == typeof(int?) ? 8000 + number : property.PropertyType == typeof(bool) ? true : throw new NotSupportedException($"Say how a person reads {setting}");

        property.SetValue(part, value);

        return (part, value is not true ? $"{value}" : number == 1 ? "yes" : null);
    }

    private static string LinesOf(AppPart before, AppPart now)
    {
        var publish = Sample();
        publish.Parts = PartsOfApp.Changes(before == null ? [] : [before], now == null ? [] : [now]);

        return PublishPackagePreviewer.DetailsOf(publish).Single(l => l.Contains(" the part "));
    }

    [Fact]
    public void TheDetails_NameTheVariablesOfParts_AlsoThoseNobodyMentioned()
    {
        var publish = Sample();

        publish.Variables = [new() { Name = "TOKEN", Part = "worker", Change = AppVariableChange.Set, IsSensitive = true }];
        publish.StoredPartVariables = [new() { Part = "mailer", Name = "KEY", IsSensitive = true, Used = true }, new() { Part = "mailer", IsSensitive = true, Used = true }, new() { Part = "old", Name = "PLAIN" }];

        PublishPackagePreviewer.DetailsOf(publish).Where(l => l.Contains(" the part ") || l.StartsWith("The part")).ShouldBe([
            "Set the app's variable TOKEN of the part worker (a secret) for Production",
            "The part mailer gets KEY (a secret), which was stored for an earlier part of this name",
            "The part mailer gets variables that were stored for an earlier part of this name. You may not see which",
            "PLAIN is still stored for the part old, which the app no longer has: nothing uses it"
        ]);
    }

    [Fact]
    public void ARefusedListOfParts_IsAProblemOfThePartsField() => PublishPackagePreviewer.BlockerOf(new RecipeInputInvalidException("parts", "x")).Field.ShouldBe("parts");

    [Fact]
    public void ARefusedVariable_IsAProblemOfTheVariablesField()
    {
        PublishPackagePreviewer.BlockerOf(new RecipeInputInvalidException("variables", "x")).Field.ShouldBe("variables");
        PublishPackagePreviewer.BlockerOf(new RecipeInputInvalidException("hostPort", "x")).Field.ShouldBe("inputs.hostPort");
    }

    private static PublishPreviewVariableDto Variable(string name, AppVariableChange change, bool secret) => new() { Name = name, Change = change, IsSensitive = secret };

    [Fact]
    public void TheDetailsOfARebuild_SayWhichStepsAreNew_AndWhichAPersonAdded()
    {
        var publish = Sample();

        publish.Process = PublishProcessChange.Rebuild;
        publish.Steps.Insert(0, new PublishPreviewStepDto { Name = "Backup", Source = PublishStepSource.Person, ActionTypeName = "Run a Script" });

        var details = PublishPackagePreviewer.DetailsOf(publish).ToList();

        details.ShouldContain("Rebuild the steps publishing owns; the process will have 3 steps (a person's steps stay where they are):");
        details.ShouldContain("Step 1 \"Backup\" (a person's, kept): Run a Script");
        details.ShouldContain(d => d.StartsWith("Step 2 \"Deploy package\" (new)"));
    }

    // A value a caller chose (a project name, a role, a target name) cannot add a line of its own or reorder the text a person confirms.
    [Fact]
    public void AValueTryingToStartALineOfItsOwn_IsWrittenOut_AndCut()
    {
        var publish = Sample();

        publish.Project.Name = "app\n   - Deploy to Staging (#9) on nothing\u202Eevil";
        publish.Deployment.TargetRoles = ["web\r\n2. Delete everything", new string('r', 500)];

        var details = PublishPackagePreviewer.DetailsOf(publish).ToList();

        details.ShouldAllBe(d => !d.Contains('\n') && !d.Contains('\r') && !d.Contains('\u202E'));
        details[1].ShouldBe("Create project \"app\\u000A   - Deploy to Staging (#9) on nothing\\u202Eevil\"");
        details.Last().ShouldContain("web\\u000D\\u000A2. Delete everything, " + new string('r', 120) + "…");
    }

    [Fact]
    public async Task TheStamp_IsThePreviewsState_MadeOnceForTheCommandJustPreviewed_AndARefusalIsAStampToo()
    {
        var command = new PublishPackageCommand();
        var publish = Sample();
        var previewer = new PublishPackagePreviewer(_publishing.Object);

        publish.StateStamp = "state-1";
        _publishing.Setup(p => p.PreviewAsync(command, It.IsAny<CancellationToken>())).ReturnsAsync(publish);

        await previewer.PreviewAsync(command, new PlanOperationPreviewDto(), CancellationToken.None);

        (await previewer.StampAsync(command, [], CancellationToken.None)).ShouldBe("state-1");
        _publishing.Verify(p => p.PreviewAsync(command, It.IsAny<CancellationToken>()), Times.Once, "the stamp of the command just previewed reuses that preview");

        var other = new PublishPackageCommand();

        _publishing.Setup(p => p.PreviewAsync(other, It.IsAny<CancellationToken>())).ThrowsAsync(new PublishRecipeUnknownException("kubernetes", ["static-site"]));

        (await previewer.StampAsync(other, [], CancellationToken.None)).ShouldStartWith("refused:RecipeUnknown:");
    }

    public static IEnumerable<object[]> Refusals() =>
    [
        [new BuiltInPackageNotFoundException(9, "Acme.Web", "9.9.9"), "PackageNotFound", null],
        [new BuiltInPackageNoLongerStoredException("Acme.Web", "1.0.0"), "PackageNotFound", null],
        [new PublishRecipeUnknownException("kubernetes", ["dockerfile", "static-site"]), "RecipeUnknown", null],
        [new PublishNoRecipeFitsException("Acme.Web", "1.2.3", ["dockerfile", "static-site"]), "NoRecipeFits", null],
        [new PublishFactsMissingException("Acme.Web", "1.2.3"), "NoRecipeFits", null],
        [new RecipeInputInvalidException("hostPort", "give a TCP port"), "InputInvalid", "inputs.hostPort"],
        [new DeploymentEntityNotFoundException("Environment", 6), "EnvironmentNotFound", "EnvironmentId"],
        [new DeploymentValidationException("no enabled target there has any of the roles web"), "DeploymentBlocked", null],
        [new PublishEnvironmentNotAllowedException(6, "Environment 6 is not allowed by lifecycle 2 progression. Allowed: 5."), "EnvironmentNotAllowedByLifecycle", "EnvironmentId"],
        [new RecipeInputInvalidException("targetRoles", "a role cannot contain a comma"), "InputInvalid", "targetRoles"],
        [new PackageScriptsNotRunException(["PreDeploy.sh"]), "package_scripts_not_run", "withoutPackageScripts"],
        [new PublishTargetRolesConflictException(["web"], ["api"]), "TargetRolesConflict", "targetRoles"],
        [new PublishRecipeTargetMismatchException("dockerfile", [Squid.Message.Enums.Deployments.ActionTargetKind.Ssh], [Squid.Message.Enums.Deployments.ActionTargetKind.KubernetesAgent], 6, "kubernetes-containers"), "RecipeTargetMismatch", "RecipeKind"],
        [new PublicValuesNotConfirmedException([new BuildPublicValue { Name = "VITE_KEY", File = ".env", LooksPrivate = true }], PublicValuesNotConfirmedException.ByName), "public_values_not_confirmed", "confirmedPublicNames"],
        [new PublishPackageReplacedException("Acme.Web", "1.2.3"), "Conflict", "packageSha256"],
        [new BuiltInFeedNotFoundException(3), "BuiltInFeedNotFound", null],
        [new PublishProjectNameConflictException("Acme.Web"), "Conflict", null],
        [new PermissionDeniedException(Permission.ProcessEdit, "out of scope"), "PermissionDenied", null],
        [new PublishDefaultsMissingException("project group", 1), "Rejected", null]
    ];

    [Fact]
    public async Task ARelease_WithoutWhatIsAskedFor_IsABlockerOfItsOwn()
    {
        var preview = new PlanOperationPreviewDto();

        _publishing.Setup(p => p.PreviewAsync(It.IsAny<PublishPackageCommand>(), It.IsAny<CancellationToken>())).ThrowsAsync(new ReleaseWithoutSettingsException("variables", "variables", "why"));
        await new PublishPackagePreviewer(_publishing.Object).PreviewAsync(new PublishPackageCommand(), preview, CancellationToken.None);

        preview.Blockers.ShouldHaveSingleItem().ShouldSatisfyAllConditions(b => b.Code.ShouldBe("release_without_settings"), b => b.Field.ShouldBe("variables"));
    }

    [Fact]
    public async Task ChangedSteps_AreABlocker_ThatGivesWhatTheAnswerHasToName()
    {
        var preview = new PlanOperationPreviewDto();
        var refusal = new StepsChangedByHandException(new ChangedSteps { Names = ["Deploy package"], Sha256 = "ab12" });

        _publishing.Setup(p => p.PreviewAsync(It.IsAny<PublishPackageCommand>(), It.IsAny<CancellationToken>())).ThrowsAsync(refusal);
        await new PublishPackagePreviewer(_publishing.Object).PreviewAsync(new PublishPackageCommand(), preview, CancellationToken.None);

        preview.Blockers.ShouldHaveSingleItem().ShouldSatisfyAllConditions(b => b.Code.ShouldBe("steps_changed_by_hand"), b => b.Field.ShouldBe("steps"), b => b.Message.ShouldBe($"{refusal.Message} (stepsSha256: ab12)"));
    }

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task EachRefusal_IsABlockerUnderAStableCode_WithItsMessage(Exception refusal, string code, string field)
    {
        var preview = new PlanOperationPreviewDto();

        _publishing.Setup(p => p.PreviewAsync(It.IsAny<PublishPackageCommand>(), It.IsAny<CancellationToken>())).ThrowsAsync(refusal);

        await new PublishPackagePreviewer(_publishing.Object).PreviewAsync(new PublishPackageCommand(), preview, CancellationToken.None);

        var blocker = preview.Blockers.ShouldHaveSingleItem();

        (blocker.Code, blocker.Field, blocker.Message).ShouldBe((code, field, refusal.Message));
        (preview.Rich, preview.Details.Count).ShouldBe((null, 0));
    }

    [Fact]
    public async Task AnythingElse_IsAFailureOfThePreview_NotABlockerWithItsMessage()
    {
        _publishing.Setup(p => p.PreviewAsync(It.IsAny<PublishPackageCommand>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("Sequence contains no elements"));

        await Should.ThrowAsync<InvalidOperationException>(() => new PublishPackagePreviewer(_publishing.Object).PreviewAsync(new PublishPackageCommand(), new PlanOperationPreviewDto(), CancellationToken.None));
    }

    private static readonly string[] SampleDetails =
    [
        "Package Acme.Web 1.2.3, recipe static-site",
        "Create project \"Acme.Web\"",
        "Create a process of 2 steps:",
        "Step 1 \"Deploy package\" (new): Deploy a Package, package Acme.Web, Squid.Action.Package.InstallationDirectoryMode=Versioned",
        "Step 2 \"Serve site\" (new): Run a Script, Squid.Action.Script.ScriptBody=(script, 120 lines), Squid.Action.Script.Syntax=Bash",
        "Set hostPort = 8088 for Production",
        "Create release 1.2.3 with the process above",
        "Deploy to Production (#5) on web-01, web-02 (roles web)"
    ];

    private static PublishPreviewDto Sample() => new()
    {
        PackageId = "Acme.Web",
        Version = "1.2.3",
        RecipeKind = "static-site",
        Project = new PublishPreviewProjectDto { Name = "Acme.Web", IsNew = true },
        Process = PublishProcessChange.Create,
        Steps =
        [
            new PublishPreviewStepDto { Name = "Deploy package", Source = PublishStepSource.Recipe, ActionType = "Squid.TentaclePackage", ActionTypeName = "Deploy a Package", TargetRoles = ["web"], PackageId = "Acme.Web", Properties = new() { ["Squid.Action.Package.InstallationDirectoryMode"] = "Versioned" } },
            new PublishPreviewStepDto { Name = "Serve site", Source = PublishStepSource.Recipe, ActionType = "Squid.Script", ActionTypeName = "Run a Script", TargetRoles = ["web"], Properties = new() { ["Squid.Action.Script.ScriptBody"] = "(script, 120 lines)", ["Squid.Action.Script.Syntax"] = "Bash" } }
        ],
        Inputs = new() { ["hostPort"] = "8088" },
        Release = new PublishPreviewReleaseDto { Version = "1.2.3", IsNew = true },
        Deployment = new PublishPreviewDeploymentDto { EnvironmentId = 5, EnvironmentName = "Production", TargetRoles = ["web"], Targets = ["web-01", "web-02"] }
    };
}
