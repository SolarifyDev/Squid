using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Recipes.Dockerfile;
using Squid.Message.Commands.Publishing;
using Squid.Message.Constants;
using Squid.Message.Models.Publishing;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>The folder an app keeps, on the real schema: remembered for each environment, in the release that is deployed, and never lost by a publish that says nothing about it.</summary>
public partial class PublishPackageIntegrationTests
{
    private static readonly string KeepFolderVariable = PlanInputVariables.Name(PlanInputNames.KeepFolder);

    private Task<PublishPackageResponseData> PublishKeepingAsync(Space space, string version, string folder, int? environmentId = null)
    {
        var command = PublishCommand(space);
        (command.Version, command.RecipeKind) = (version, DockerfileRecipe.RecipeKind);

        if (environmentId != null) command.EnvironmentId = environmentId.Value;
        if (folder != null) command.Inputs = new(command.Inputs) { [PlanInputNames.KeepFolder] = folder };

        return Run<IPublishService, PublishPackageResponseData>(p => p.PublishAsync(command, CancellationToken.None));
    }

    private async Task<Dictionary<int, string>> KeptFoldersAsync(int projectId)
    {
        var project = await ProjectAsync(projectId);

        return await Run<IPublishedProjectDataProvider, Dictionary<int, string>>(p => p.FindEnvironmentVariableValuesAsync(project.VariableSetId, KeepFolderVariable, CancellationToken.None));
    }

    [Fact]
    public async Task TheKeptFolder_IsRemembered_UntilSomebodyGivesAnother()
    {
        var space = await SetUpAsync();
        for (var i = 0; i < 5; i++) await PushAsync(space.SpaceId, DockerfileApp($"{i}"), $"1.0.{i}");

        var app = await PublishKeepingAsync(space, "1.0.0", null);
        var environment = PublishCommand(space).EnvironmentId;
        (await KeptFoldersAsync(app.ProjectId)).Values.ShouldAllBe(v => string.IsNullOrEmpty(v));

        (await PublishKeepingAsync(space, "1.0.1", "/data/")).ProcessUpdated.ShouldBeTrue("the script now takes the files along");
        (await KeptFoldersAsync(app.ProjectId))[environment].ShouldBe("/data");

        (await PublishKeepingAsync(space, "1.0.2", null)).ProcessUpdated.ShouldBeFalse();
        (await KeptFoldersAsync(app.ProjectId))[environment].ShouldBe("/data");

        await PublishKeepingAsync(space, "1.0.3", "/other");
        (await KeptFoldersAsync(app.ProjectId))[environment].ShouldBe("/other");

        (await PublishKeepingAsync(space, "1.0.4", "")).ProcessUpdated.ShouldBeTrue("nothing is kept anywhere, so it has its old script again");
        (await KeptFoldersAsync(app.ProjectId))[environment].ShouldBeEmpty();
    }

    [Fact]
    public async Task AVersionFromBeforeTheFolder_IsRefused_AndChangesNothing()
    {
        var space = await SetUpAsync();
        for (var i = 0; i < 2; i++) await PushAsync(space.SpaceId, DockerfileApp($"{i}"), $"1.0.{i}");

        await PublishKeepingAsync(space, "1.0.0", null);
        var app = await PublishKeepingAsync(space, "1.0.1", "/data");

        (await Should.ThrowAsync<ReleaseWithoutSettingsException>(() => PublishKeepingAsync(space, "1.0.0", null))).Missing.ShouldBe(ReleaseSettings.Files);

        (await PublishKeepingAsync(space, "1.0.1", null)).ProcessUpdated.ShouldBeFalse("its own version still goes");
        (await KeptFoldersAsync(app.ProjectId)).Values.ShouldContain("/data");
    }
}
