using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Deployments.Releases.Exceptions;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.PublicValueChecks;
using Squid.Message.Commands.Apps;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Deployments.Release;

namespace Squid.IntegrationTests.Services.Apps;

/// <summary>A release of an app that Squid builds, made without publishing: the API and the Deploy page send the same command. Nobody can confirm there, so a value nobody confirmed is refused before anything is stored.</summary>
public partial class AppSetupIntegrationTests
{
    private const string NewValue = PrivateValue + "_new";

    // The app is online with a confirmed value; 1.0.1 has the same one, 1.0.2 another.
    private async Task<(World World, PublishAppResponseData App, CreateReleaseSelectedPackageDto Chosen)> SetUpWithBuiltAppAsync()
    {
        var world = await SetUpWithSiteAsync();
        var app = await PublishSiteAsync(world, sha256: await ShaOfAsync());

        await PushAsync(world.SpaceId, SitePackage, "1.0.1", Site("two"));
        await PushAsync(world.SpaceId, SitePackage, "1.0.2", Site(value: NewValue));

        var stored = await ReadAsync(r => r.QueryNoTracking<ReleaseSelectedPackage>(p => p.ReleaseId == app.ReleaseId).SingleAsync());

        return (world, app, new CreateReleaseSelectedPackageDto { ActionName = stored.ActionName, FeedId = stored.FeedId, PackageReferenceName = stored.PackageReferenceName });
    }

    private Task<ReleaseDto> ReleaseAsync(World world, int projectId, params CreateReleaseSelectedPackageDto[] selected) => AsAsync(world.Owner, async mediator =>
        (await mediator.SendAsync<CreateReleaseCommand, CreateReleaseResponse>(new CreateReleaseCommand { SpaceId = world.SpaceId, ProjectId = projectId, Version = "9.0.0", SelectedPackages = [.. selected] })).Data);

    private static CreateReleaseSelectedPackageDto With(CreateReleaseSelectedPackageDto chosen, string version, string name = null) => new() { ActionName = chosen.ActionName, FeedId = chosen.FeedId, PackageReferenceName = name ?? chosen.PackageReferenceName, Version = version };

    [Theory]
    [InlineData("the version")]
    [InlineData("nothing, so the newest")]
    [InlineData("a harmless version first")]
    [InlineData("another package's name")]
    public async Task AReleaseMadeByHand_WithAValueNobodyConfirmed_IsRefused_AndNothingIsStored(string chooses)
    {
        var (world, app, chosen) = await SetUpWithBuiltAppAsync();
        await PushAsync(world.SpaceId, "Other", "1.0.2", Zip(("index.html", "harmless")));
        var before = await MadeAsync();

        CreateReleaseSelectedPackageDto[] selected = chooses switch
        {
            "the version" => [With(chosen, "1.0.2")],
            "a harmless version first" => [With(chosen, "1.0.1"), With(chosen, "1.0.2")],
            "another package's name" => [With(chosen, "1.0.2", "Other")],
            _ => []
        };

        var refusal = await Should.ThrowAsync<PublicValuesNotConfirmedException>(() => ReleaseAsync(world, app.ProjectId, selected));

        refusal.Message.ShouldContain(PublicValuesNotConfirmedException.InApps);
        refusal.Message.ShouldNotContain(NewValue);
        (await MadeAsync()).ShouldBe(before);
    }

    [Fact]
    public async Task AReleaseMadeByHand_WithTheConfirmedValue_IsMade()
    {
        var (world, app, chosen) = await SetUpWithBuiltAppAsync();

        var release = await ReleaseAsync(world, app.ProjectId, With(chosen, "1.0.1"));

        (await ReadAsync(r => r.QueryNoTracking<ReleaseSelectedPackage>(p => p.ReleaseId == release.Id).SingleAsync())).Version.ShouldBe("1.0.1", "it is stored with its package, so the transaction was committed");
    }

    // Otherwise one file could be looked at and another one released.
    [Fact]
    public async Task WhileAReleaseIsMade_ItsVersionCannotBeReplaced()
    {
        var (world, app, chosen) = await SetUpWithBuiltAppAsync();
        var project = await ReadAsync(r => r.QueryNoTracking<Project>(p => p.Id == app.ProjectId).SingleAsync());
        var before = await ShaOfAsync("1.0.1");

        await Run<IReleasePublicValues>(async check =>
        {
            await using var held = await check.HoldConfirmedAsync(project, new CreateReleaseCommand { ProjectId = project.Id, SelectedPackages = [With(chosen, "1.0.1")] }, null, CancellationToken.None);

            held.ShouldNotBeNull();
            await Should.ThrowAsync<Exception>(() => PushAsync(world.SpaceId, SitePackage, "1.0.1", Site(value: NewValue), replace: true));
        });

        (await ShaOfAsync("1.0.1")).ShouldBe(before);
        await PushAsync(world.SpaceId, SitePackage, "1.0.1", Site(value: NewValue), replace: true);
    }

    // Which file it builds is known when it deploys, and then it is too late to look.
    [Theory]
    [InlineData(null)]
    [InlineData("#{Site.Version}")]
    public async Task AVersionThatIsOnlyKnownLater_IsRefused(string selected)
    {
        var (world, app, chosen) = await SetUpWithBuiltAppAsync();
        var before = await MadeAsync();
        var action = await ReadAsync(r => r.QueryNoTracking<DeploymentAction>(a => a.Name == chosen.ActionName).SingleAsync());
        await AddAsync(new DeploymentActionProperty { ActionId = action.Id, PropertyName = SpecialVariables.Action.PackageVersion, PropertyValue = "#{Site.Version}" });

        var refusal = await Should.ThrowAsync<ReleaseBuiltVersionUnknownException>(() => ReleaseAsync(world, app.ProjectId, selected == null ? [] : [With(chosen, selected)]));

        refusal.Message.ShouldContain(chosen.ActionName);
        (await MadeAsync()).ShouldBe(before);
    }

    [Fact]
    public async Task AReleaseThatExists_DeploysAsItIs()
    {
        var (world, app, _) = await SetUpWithBuiltAppAsync();
        await SqlAsync($"DELETE FROM public_value_confirmation");
        var before = await MadeAsync();

        await AsAsync(world.Owner, mediator => mediator.SendAsync<Squid.Message.Commands.Deployments.Deployment.CreateDeploymentCommand, Squid.Message.Commands.Deployments.Deployment.CreateDeploymentResponse>(new() { SpaceId = world.SpaceId, ReleaseId = app.ReleaseId, EnvironmentId = world.EnvironmentId }));

        (await MadeAsync()).ShouldBe(before with { Deployments = before.Deployments + 1, Tasks = before.Tasks + 1 });
    }

    [Theory]
    [InlineData("1.0.1", null)]
    [InlineData("1.0.2", PlanIssueCodes.PublicValuesNotConfirmed)]
    public async Task APlanOfAnAgent_SaysItBeforeItIsApplied(string version, string blocker)
    {
        var (world, app, chosen) = await SetUpWithBuiltAppAsync();
        var command = new CreateReleaseCommand { SpaceId = world.SpaceId, ProjectId = app.ProjectId, Version = "9.0.0", SelectedPackages = [With(chosen, version)] };

        var operation = (await PreviewPlanAsync(world, await WithKeyAsync(world.Owner), CallerOrigin.Mcp, OperationOf(command))).Operations.Single();

        operation.Blockers.Select(b => b.Code).ShouldBe(new[] { blocker }.Where(b => b != null));
    }
}
