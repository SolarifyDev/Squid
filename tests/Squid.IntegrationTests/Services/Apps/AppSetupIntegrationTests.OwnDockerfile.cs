using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Message.Commands.Apps;
using Squid.Message.Enums.Apps;
using Squid.Message.Models.Publishing;

namespace Squid.IntegrationTests.Services.Apps;

/// <summary>
/// An app Squid builds whose project gets a Dockerfile: published from the Apps page, where nobody can name a recipe. Real PostgreSQL and permissions; nothing is built or deployed.
/// </summary>
public partial class AppSetupIntegrationTests
{
    private const string OwnDockerfile = "FROM nginx\nEXPOSE 80\n";

    // With an .npmrc it names a private registry, which Squid cannot build with.
    private static byte[] ShopSite(string file, string dockerfile = null)
    {
        List<(string, string)> files = [("package.json", """{"name":"shop","scripts":{"build":"vite build"},"devDependencies":{"vite":"^7.0.0"}}"""), (file, file == ".npmrc" ? "registry=https://npm.acme.example/" : """{"name":"shop","lockfileVersion":3,"packages":{}}"""), ("index.html", file)];

        if (dockerfile != null) files.Add(("Dockerfile", dockerfile));

        return Zip([.. files]);
    }

    private Task<string> RecipeOfAsync(int projectId) => ReadAsync(async r => PublishedProjectMarker.TryParse((await r.QueryNoTracking<Project>(p => p.Id == projectId).SingleAsync()).Json)?.Recipe);

    // The refusal says "Add a Dockerfile to the project".
    [Fact]
    public async Task AnAppSquidCanNoLongerBuild_IsPublishedWithTheDockerfileThePersonAdds()
    {
        var world = await SetUpAsync();
        await PushAsync(world.SpaceId, SitePackage, "1.0.0", ShopSite("package-lock.json"));
        await PushAsync(world.SpaceId, SitePackage, "1.0.1", ShopSite(".npmrc"));
        await PushAsync(world.SpaceId, SitePackage, "1.0.2", ShopSite(".npmrc", OwnDockerfile));

        var app = await PublishSiteAsync(world);
        (await RecipeOfAsync(app.ProjectId)).ShouldBe("build");

        (await Should.ThrowAsync<RecipeInputInvalidException>(() => PublishSiteAsync(world, version: "1.0.1", projectId: app.ProjectId))).Message.ShouldContain("Add a Dockerfile to the project");
        (await RecipeOfAsync(app.ProjectId)).ShouldBe("build", "a refused version changes nothing");

        (await PublishSiteAsync(world, version: "1.0.2", projectId: app.ProjectId)).ProjectId.ShouldBe(app.ProjectId);
        (await RecipeOfAsync(app.ProjectId)).ShouldBe("dockerfile");
    }

    [Fact]
    public async Task ARunOfTheAppsPage_DoesTheSame()
    {
        var world = await SetUpAsync();
        await PushAsync(world.SpaceId, SitePackage, "1.0.0", ShopSite("package-lock.json"));
        await PushAsync(world.SpaceId, SitePackage, "1.0.1", ShopSite(".npmrc", OwnDockerfile));
        var app = await PublishSiteAsync(world);

        var run = await StartAsync(world, null, c => (c.PackageId, c.Version, c.ProjectId) = (SitePackage, "1.0.1", app.ProjectId));
        await RunQueuedAsync();

        var state = await StateAsync(run.Id);
        state.Run.Status.ShouldBe(AppSetupStatus.Waiting, state.Run.ResultDetail);
        (await RecipeOfAsync(app.ProjectId)).ShouldBe("dockerfile");
    }

    [Fact]
    public async Task AnAppSquidStillBuilds_StaysAsItIs_WhenAVersionBringsADockerfile()
    {
        var world = await SetUpAsync();
        await PushAsync(world.SpaceId, SitePackage, "1.0.0", ShopSite("package-lock.json"));
        await PushAsync(world.SpaceId, SitePackage, "1.0.1", ShopSite("package-lock.json", OwnDockerfile));

        var app = await PublishSiteAsync(world);
        await PublishSiteAsync(world, version: "1.0.1", projectId: app.ProjectId);

        (await RecipeOfAsync(app.ProjectId)).ShouldBe("build");
    }

    // A site of Squid's own web server has no port to choose, so what is sent for it is not kept either.
    [Theory]
    [InlineData("""{"name":"shop","scripts":{"start":"node server.js"}}""", "5000", "5000")]
    [InlineData("""{"name":"shop","scripts":{"build":"vite build"},"devDependencies":{"vite":"^7.0.0"}}""", null, null)]
    public async Task ThePortOfAnAppSquidBuilds_IsKeptForItsNextVersion(string packageJson, string first, string next)
    {
        var world = await SetUpAsync();
        foreach (var version in new[] { "1.0.0", "1.0.1" }) await PushAsync(world.SpaceId, SitePackage, version, Zip(("package.json", packageJson), ("server.js", version)));

        var app = await PublishAsync("1.0.0", null, 5000);
        (await RecipeOfAsync(app.ProjectId)).ShouldBe("build");
        (await PortAsync()).ShouldBe(first);

        await PublishAsync("1.0.1", app.ProjectId, null);
        (await PortAsync()).ShouldBe(next);

        Task<PublishAppResponseData> PublishAsync(string version, int? projectId, int? port) => AsAsync(world.Owner, async mediator =>
            (await mediator.SendAsync<PublishAppCommand, PublishAppResponse>(new PublishAppCommand { SpaceId = world.SpaceId, ProjectId = projectId, Name = "Shop", MachineId = world.MachineId, PackageId = SitePackage, Version = version, ContainerPort = port })).Data);

        async Task<string> PortAsync()
        {
            var project = await ReadAsync(r => r.QueryNoTracking<Project>(p => p.Id == app.ProjectId).SingleAsync());
            var environment = await ReadAsync(r => r.QueryNoTracking<Deployment>(d => d.ProjectId == app.ProjectId).Select(d => d.EnvironmentId).FirstAsync());

            return await Run<IPublishedProjectDataProvider, string>(p => p.FindEnvironmentVariableValueAsync(project.VariableSetId, PlanInputVariables.Name(PlanInputNames.ContainerPort), environment, CancellationToken.None));
        }
    }
}
