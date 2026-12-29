using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Persistence.Entities.Events;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.AppDockerfiles;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Commands.Publishing;
using Squid.Message.Constants;
using Squid.Message.Models.Publishing;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>The Dockerfile an app is given, on the real schema: kept in its steps and with every release, remembered by the project, and written down nowhere else.</summary>
public partial class PublishPackageIntegrationTests
{
    private const string FirstText = "FROM busybox:1.35\nCOPY . /www\nEXPOSE 8080\nLABEL v=\"#{Squid.Release.Number} {{AppName}}\"\nCMD [\"httpd\", \"-f\"]\n";
    private const string OtherText = "FROM busybox:1.36\nCOPY . /www\nEXPOSE 8080\nCMD [\"httpd\", \"-f\"]\n";

    private static byte[] WithoutDockerfile(string content = "x") => Zip(("app.txt", content));

    private Task<PublishPackageResponseData> PublishTextAsync(Space space, string version, string text, string recipe = null)
    {
        var command = PublishCommand(space);
        (command.Version, command.RecipeKind, command.Dockerfile) = (version, recipe, text);

        return Run<IPublishService, PublishPackageResponseData>(p => p.PublishAsync(command, CancellationToken.None));
    }

    private async Task<string> TextOfStepsAsync(int projectId)
    {
        var processId = (await ProjectAsync(projectId)).DeploymentProcessId;
        var kept = await Run<IPublishedProjectDataProvider, List<string>>(p => p.OwnedActionPropertyValuesAsync(processId, null, SpecialVariables.Publishing.AppDockerfile, CancellationToken.None));

        return kept.Select(DockerfileOfApp.TryRead).SingleOrDefault(t => t != null);
    }

    private async Task<string> TextOfReleaseAsync(int releaseId)
    {
        var release = await QueryAsync(r => r.QueryNoTracking<ReleaseEntity>(x => x.Id == releaseId).SingleAsync());
        var process = await Run<IDeploymentSnapshotService, Squid.Message.Models.Deployments.Snapshots.DeploymentProcessSnapshotDto>(s => s.LoadProcessSnapshotAsync(release.ProjectDeploymentProcessSnapshotId, CancellationToken.None));

        return DockerfileOfApp.Of(process.Data);
    }

    private async Task<PublishedProjectMarker> MarkerAsync(int projectId) => PublishedProjectMarker.TryParse((await ProjectAsync(projectId)).Json);

    private async Task PushAllAsync(Space space, params byte[][] versions)
    {
        for (var i = 0; i < versions.Length; i++) await PushAsync(space.SpaceId, versions[i], $"1.0.{i}");
    }

    [Fact]
    public async Task ATextThatIsGivenOnce_StaysWithTheApp_AndEachVersionKeepsItsOwn()
    {
        var space = await SetUpAsync();
        await PushAllAsync(space, WithoutDockerfile("0"), WithoutDockerfile("1"), WithoutDockerfile("2"));

        var first = await PublishTextAsync(space, "1.0.0", FirstText);
        var second = await PublishTextAsync(space, "1.0.1", null);
        var third = await PublishTextAsync(space, "1.0.2", OtherText);
        var back = await PublishTextAsync(space, "1.0.0", null);

        (await TextOfReleaseAsync(first.ReleaseId)).ShouldBe(FirstText);
        (await TextOfReleaseAsync(second.ReleaseId)).ShouldBe(FirstText);
        (await TextOfReleaseAsync(third.ReleaseId)).ShouldBe(OtherText);
        (second.ProcessUpdated, third.ProcessUpdated, back.ProcessUpdated).ShouldBe((false, true, false));
        back.ReleaseId.ShouldBe(first.ReleaseId, "going back builds what that version was built with");
        (await TextOfStepsAsync(first.ProjectId)).ShouldBe(OtherText);
        (await MarkerAsync(first.ProjectId)).DockerfileSha256.ShouldBe(new AppDockerfileCheck().Check(OtherText).Sha256);
    }

    [Fact]
    public async Task ACorrectedTextForTheSameVersion_IsRefused_AndChangesNothing()
    {
        var space = await SetUpAsync();
        await PushAllAsync(space, WithoutDockerfile());
        var app = await PublishTextAsync(space, "1.0.0", FirstText);
        var before = (await ProjectAsync(app.ProjectId)).Json;

        (await Should.ThrowAsync<ReleaseWithoutSettingsException>(() => PublishTextAsync(space, "1.0.0", OtherText))).Missing.ShouldBe("dockerfile");

        (await ProjectAsync(app.ProjectId)).Json.ShouldBe(before);
        (await TextOfStepsAsync(app.ProjectId)).ShouldBe(FirstText);
        (await PublishTextAsync(space, "1.0.0", FirstText)).ReleaseId.ShouldBe(app.ReleaseId, "the same text is no other version");
    }

    [Fact]
    public async Task ADockerfileOfTheProject_IsBuiltInstead_AndTheTextIsUsedAgainWithoutIt()
    {
        var space = await SetUpAsync();
        await PushAllAsync(space, WithoutDockerfile("0"), DockerfileApp("1"), WithoutDockerfile("2"));

        var given = await PublishTextAsync(space, "1.0.0", FirstText);
        var own = await PublishTextAsync(space, "1.0.1", null);

        (await ScriptOfAsync(own.ProjectId)).ShouldNotContain("read_squid_var DOCKERFILE");
        (await TextOfReleaseAsync(own.ReleaseId)).ShouldBe(FirstText);

        await PublishTextAsync(space, "1.0.2", null);

        (await ScriptOfAsync(given.ProjectId)).ShouldContain("read_squid_var DOCKERFILE");
    }

    [Fact]
    public async Task ATextThatIsTakenAway_IsGone_AndTheRecipeIsChosenAsForAnyProject()
    {
        var space = await SetUpAsync();
        await PushAllAsync(space, StaticSite("0"), StaticSite("1"), StaticSite("2"));

        var given = await PublishTextAsync(space, "1.0.0", FirstText);
        (await MarkerAsync(given.ProjectId)).Recipe.ShouldBe("dockerfile");

        var without = await PublishTextAsync(space, "1.0.1", "");
        await PublishTextAsync(space, "1.0.2", null);

        (await MarkerAsync(given.ProjectId)).ShouldSatisfyAllConditions(m => m.Recipe.ShouldBe("static-site"), m => m.DockerfileSha256.ShouldBe(""));
        (await TextOfStepsAsync(given.ProjectId)).ShouldBeNull();
        (await TextOfReleaseAsync(without.ReleaseId)).ShouldBeNull();
        (await PublishTextAsync(space, "1.0.0", null)).ReleaseId.ShouldBe(given.ReleaseId, "the version from before still builds its text");
    }

    // What an older server leaves: its own marker and the steps made as if there were no Dockerfile, and everything else of the project as it was, the SHA-256 with it.
    [Fact]
    public async Task AfterAnOlderServerPublished_TheNextPublishSaysWhatToDo()
    {
        var space = await SetUpAsync();
        await PushAllAsync(space, StaticSite("0"), StaticSite("1"), StaticSite("2"));
        var app = await PublishTextAsync(space, "1.0.0", FirstText);
        await PublishAsAnOlderServerAsync(space, "1.0.1", app.ProjectId);

        var refused = await Should.ThrowAsync<RecipeInputInvalidException>(() => PublishTextAsync(space, "1.0.2", null));

        refused.Input.ShouldBe("dockerfile");
        refused.Reason.ShouldContain(new AppDockerfileCheck().Check(FirstText).Sha256);
        refused.Reason.ShouldContain("Give it again, or give an empty one");
        (await TextOfReleaseAsync(app.ReleaseId)).ShouldBe(FirstText, "the version from before still has it");

        await PublishTextAsync(space, "1.0.2", FirstText);
        (await TextOfStepsAsync(app.ProjectId)).ShouldBe(FirstText);
    }

    // The history of a space is read by more people than an app's steps. Ids and names are all it holds.
    [Fact]
    public async Task TheHistoryOfTheSpace_HoldsNoWordOfTheText()
    {
        var space = await SetUpAsync();
        await PushAllAsync(space, WithoutDockerfile("0"), WithoutDockerfile("1"));

        await PublishTextAsync(space, "1.0.0", FirstText);
        await PublishTextAsync(space, "1.0.1", OtherText);

        var events = await QueryAsync(r => r.QueryNoTracking<Event>().ToListAsync());
        var snapshots = await QueryAsync(r => r.QueryNoTracking<EventDocumentSnapshot>().ToListAsync());
        var written = System.Text.Json.JsonSerializer.Serialize(new { events, snapshots });

        events.ShouldNotBeEmpty();
        written.ShouldNotContain("busybox");
        written.ShouldNotContain(Convert.ToBase64String("FROM busybox"u8)[..12]);
    }

    private async Task<string> ScriptOfAsync(int projectId)
    {
        var processId = (await ProjectAsync(projectId)).DeploymentProcessId;
        var scripts = await Run<IPublishedProjectDataProvider, List<string>>(p => p.OwnedActionPropertyValuesAsync(processId, null, SpecialVariables.Action.ScriptBody, CancellationToken.None));

        return scripts.Single(s => s != null);
    }

    private async Task PublishAsAnOlderServerAsync(Space space, string version, int projectId)
    {
        var remembered = (await MarkerAsync(projectId)).DockerfileSha256;

        await PublishTextAsync(space, version, "");

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            var project = await repository.Query<Project>(p => p.Id == projectId).SingleAsync();

            project.Json = (PublishedProjectMarker.TryParse(project.Json) with { DockerfileSha256 = remembered }).ToJson(project.Json);

            await unitOfWork.SaveChangesAsync();
        });
    }
}
