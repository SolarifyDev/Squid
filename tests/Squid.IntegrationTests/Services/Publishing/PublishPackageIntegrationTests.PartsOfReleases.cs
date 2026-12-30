using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.Deployments.Deployments;
using Squid.Core.Services.Deployments.Snapshots;
using Squid.Core.Services.Publishing.Exceptions;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.Core.Services.Publishing.Parts;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Commands.Publishing;
using Squid.Message.Models.Deployments.Deployment;
using Squid.Message.Models.Publishing;
using ReleaseEntity = Squid.Core.Persistence.Entities.Deployments.Release;

namespace Squid.IntegrationTests.Services.Publishing;

/// <summary>Going back to a version of an app with parts, on the real schema: the release says which parts it starts, and one from before the parts is refused where they may still run.</summary>
public partial class PublishPackageIntegrationTests
{
    private const string PartsMayRun = "may still run on";

    private async Task<List<AppPart>> PartsOfReleaseAsync(int releaseId)
    {
        var release = await QueryAsync(r => r.QueryNoTracking<ReleaseEntity>(x => x.Id == releaseId).SingleAsync());

        return PartsOfRelease.Of((await Run<IDeploymentSnapshotService, Squid.Message.Models.Deployments.Snapshots.DeploymentProcessSnapshotDto>(s => s.LoadProcessSnapshotAsync(release.ProjectDeploymentProcessSnapshotId, CancellationToken.None))).Data);
    }

    private async Task<List<int>> ServersOfAsync(Space space)
    {
        var all = await QueryAsync(r => r.QueryNoTracking<Machine>(m => m.SpaceId == space.SpaceId).OrderBy(m => m.Id).ToListAsync());

        return all.ConvertAll(m => m.Id);
    }

    private async Task<int> AddServerAsync(Space space, string name, string roles)
    {
        var first = await QueryAsync(r => r.QueryNoTracking<Machine>(m => m.SpaceId == space.SpaceId).OrderBy(m => m.Id).FirstAsync());

        first.Id = 0;
        first.Name = name;
        first.Slug = name;
        first.Roles = roles;

        await Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
        {
            await repository.InsertAsync(first);
            await unitOfWork.SaveChangesAsync();
        });

        return first.Id;
    }

    /// <summary>The deployment ran: it started, and came to its end on these servers.</summary>
    private Task RanAsync(PublishPackageResponseData published, params int[] succeededOn) => RanAsync(published.TaskId, succeededOn.Select(m => new PublishOutcome { MachineId = m, Port = 8080 }).ToArray());

    private Task RanAsync(int taskId, params PublishOutcome[] outcomes) => Run<IRepository, IUnitOfWork>(async (repository, unitOfWork) =>
    {
        var task = await repository.Query<ServerTask>(t => t.Id == taskId).SingleAsync();

        task.StartTime = DateTimeOffset.UtcNow;
        foreach (var outcome in outcomes.Where(o => o != null)) task.JSON = PublishOutcomeJson.With(task.JSON, outcome);

        await unitOfWork.SaveChangesAsync();
    });

    // 1.0.0 is from before the parts, 1.0.1 has two, 1.0.2 others, 1.0.3 none any more.
    private async Task<(Space Space, List<PublishPackageResponseData> Published)> AppWithHistoryAsync()
    {
        var space = await SetUpAsync();
        for (var i = 0; i < 5; i++) await PushAsync(space.SpaceId, DockerfileApp($"{i}"), $"1.0.{i}");

        List<PublishPackageResponseData> published = [await PublishPartsAsync(space, "1.0.0", null), await PublishPartsAsync(space, "1.0.1", [Api, Worker]), await PublishPartsAsync(space, "1.0.2", [Api, Worker with { Name = "mailer" }]), await PublishPartsAsync(space, "1.0.3", [])];

        return (space, published);
    }

    [Fact]
    public async Task TheRelease_KeepsTheList_AndDeploysItWhateverTheAppHasSince()
    {
        var (space, published) = await AppWithHistoryAsync();

        (await PartsOfReleaseAsync(published[0].ReleaseId)).ShouldBeNull();
        (await PartsOfReleaseAsync(published[1].ReleaseId)).ShouldBe([Api, Worker]);
        (await PartsOfReleaseAsync(published[3].ReleaseId)).ShouldBeEmpty();

        // The same list, somebody else's change in between, twice; and nothing said.
        (await PublishPartsAsync(space, "1.0.1", [Api, Worker])).ReleaseId.ShouldBe(published[1].ReleaseId);
        (await PublishPartsAsync(space, "1.0.1", [Api, Worker])).ReleaseId.ShouldBe(published[1].ReleaseId);
        (await PublishPartsAsync(space, "1.0.2", null)).ReleaseId.ShouldBe(published[2].ReleaseId);

        (await StoredPartsAsync(published[0].ProjectId)).ShouldBeEmpty("a version that has a release changes nothing about the app");

        foreach (var other in new List<AppPart>[] { [Api, Worker with { Command = "other" }], [] })
            (await Should.ThrowAsync<ReleaseWithoutSettingsException>(() => PublishPartsAsync(space, "1.0.1", other))).Missing.ShouldBe(ReleaseSettings.Parts);
    }

    // The files of the old version know nothing of the Dockerfile a part of today is built from.
    [Fact]
    public async Task GoingBack_AsksNothingAboutThePartsOfToday()
    {
        var space = await SetUpAsync();
        await PushAsync(space.SpaceId, DockerfileApp("0"), "1.0.0");
        await PushAsync(space.SpaceId, Zip(("Dockerfile", "FROM busybox\nEXPOSE 8080\n"), ("jobs/Dockerfile", "FROM busybox\n")), "1.0.1");

        var first = await PublishPartsAsync(space, "1.0.0", [Api, Worker]);
        await PublishPartsAsync(space, "1.0.1", [Api, Worker with { Folder = "jobs" }]);

        (await PublishPartsAsync(space, "1.0.0", null)).ReleaseId.ShouldBe(first.ReleaseId);
    }

    // Each step is a deployment that started: P parts, E the empty list with success, e the empty list that failed, x the one that never said how it ended, o the old version.
    [Theory]
    [InlineData("", true)]
    [InlineData("P", false)]
    [InlineData("PE", true)]
    [InlineData("Pe", false)]
    [InlineData("Px", false)]
    [InlineData("PEo", true)]
    [InlineData("PEoP", false)]
    [InlineData("PEe", true)]
    public async Task AReleaseFromBeforeTheParts_GoesOnlyWhereNoneCanRun(string history, bool goes)
    {
        var (space, published) = await AppWithHistoryAsync();
        var server = (await ServersOfAsync(space)).Single();

        foreach (var step in history)
        {
            var again = await PublishPartsAsync(space, step switch { 'P' => "1.0.1", 'o' => "1.0.0", _ => "1.0.3" }, null);

            await RanAsync(again.TaskId, step == 'x' ? null : new PublishOutcome { MachineId = server, Port = step == 'e' ? null : 8080, FailureCode = step == 'e' ? PublishFailureCodes.Unknown : null });
        }

        await ExpectAsync(goes, () => PublishPartsAsync(space, "1.0.0", null));
        await ExpectAsync(goes, () => PublishPartsAsync(space, "1.0.0", []));
        await ExpectAsync(goes, () => DeployAsync(space, published[0].ReleaseId));
        (await PreviewAsync(space, published[0].ReleaseId)).BlockingReasons.Any(r => r.Contains(PartsMayRun)).ShouldBe(!goes);

        async Task ExpectAsync(bool works, Func<Task> action)
        {
            var refused = await Record.ExceptionAsync(action);

            if (works) refused.ShouldBeNull();
            else refused.ShouldNotBeNull().Message.ShouldContain(PartsMayRun);
        }
    }

    private Task<DeploymentPreviewResult> PreviewAsync(Space space, int releaseId, params int[] servers) => Run<IDeploymentService, DeploymentPreviewResult>(d => d.PreviewDeploymentAsync(new DeploymentRequestPayload { ReleaseId = releaseId, EnvironmentId = space.EnvironmentId, SpecificMachineIds = servers.ToList() }, CancellationToken.None));

    private Task DeployAsync(Space space, int releaseId) => Run<IDeploymentService>(d => d.CreateDeploymentAsync(new CreateDeploymentCommand { SpaceId = space.SpaceId, ReleaseId = releaseId, EnvironmentId = space.EnvironmentId }, CancellationToken.None));

    // One server was made free of parts, the other was not reached; a third has nothing to do with the app.
    [Fact]
    public async Task EachServer_IsAskedForItself()
    {
        var (space, published) = await AppWithHistoryAsync();
        var first = (await ServersOfAsync(space)).Single();
        var second = await AddServerAsync(space, "second", $"[\"{Role}\"]");
        await AddServerAsync(space, "database", "[\"db\"]");

        await RanAsync(published[1], first, second);
        await RanAsync(published[3], first);

        (await LeftAloneAsync(space, published[0].ReleaseId)).ShouldBe(["second"]);
        (await LeftAloneAsync(space, published[0].ReleaseId, first)).ShouldBeEmpty();
        (await LeftAloneAsync(space, published[0].ReleaseId, second)).ShouldBe(["second"]);
        (await LeftAloneAsync(space, published[1].ReleaseId)).ShouldBeEmpty("a release that knows of parts takes them away itself");
        (await PreviewAsync(space, published[0].ReleaseId, first)).CanDeploy.ShouldBeTrue();
        (await PreviewAsync(space, published[0].ReleaseId)).BlockingReasons.ShouldContain(r => r.Contains("run on second"));
    }

    // 1.0.1 has parts and was made before 1.0.3, which has none: whichever ran last says how the server was left.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OfTwoThatRan_TheOneThatRanLast_SaysWhetherPartsMayRun(bool partsRanLast)
    {
        var (space, published) = await AppWithHistoryAsync();
        var server = (await ServersOfAsync(space)).Single();

        await RanAsync(published[partsRanLast ? 3 : 1], server);
        await RanAsync(published[partsRanLast ? 1 : 3], server);

        (await LeftAloneAsync(space, published[0].ReleaseId)).ShouldBe(partsRanLast ? ["web-1"] : []);
    }

    private Task<List<string>> LeftAloneAsync(Space space, int releaseId, params int[] servers) => Run<IRunningParts, List<string>>(p => p.FindLeftAloneAsync(releaseId, new PartsDestination(space.EnvironmentId, new DeploymentTargetFinder.DeploymentMachineSelection { SpecificMachineIds = servers.ToHashSet() }), CancellationToken.None));

    // Nothing ran when it was created. By the time it starts, the deployment before it has started the parts.
    [Fact]
    public async Task ADeployment_IsAskedAgainWhenItStarts()
    {
        var (space, published) = await AppWithHistoryAsync();
        var queued = await PublishPartsAsync(space, "1.0.0", null);

        await RanAsync(queued);
        (await StartsAsync(queued.DeploymentId)).ShouldBeNull("its own start says nothing about parts");

        await RanAsync(published[1], (await ServersOfAsync(space)).Single());
        (await StartsAsync(queued.DeploymentId)).ShouldBeOfType<DeploymentValidationException>().Message.ShouldContain(PartsMayRun);
    }

    private async Task<Exception> StartsAsync(int deploymentId)
    {
        var deployment = await QueryAsync(r => r.QueryNoTracking<Deployment>(d => d.Id == deploymentId).SingleAsync());
        var release = await QueryAsync(r => r.QueryNoTracking<ReleaseEntity>(x => x.Id == deployment.ReleaseId).SingleAsync());
        var steps = await Run<IDeploymentSnapshotService, Squid.Message.Models.Deployments.Snapshots.DeploymentProcessSnapshotDto>(s => s.LoadProcessSnapshotAsync(release.ProjectDeploymentProcessSnapshotId, CancellationToken.None));
        var context = new Squid.Core.Services.DeploymentExecution.DeploymentTaskContext { Deployment = deployment, Release = release, Project = await ProjectAsync(deployment.ProjectId), ProcessSnapshot = steps };

        return await Record.ExceptionAsync(() => Run<IRunningParts>(p => new Squid.Core.Services.DeploymentExecution.Pipeline.Phases.CheckRunningPartsPhase(p).ExecuteAsync(context, CancellationToken.None)));
    }

    [Fact]
    public async Task VariablesOfAPartTheOldVersionDoesNotHave_AreNoReason_UnlessOneIsGivenNow()
    {
        var space = await SetUpAsync();
        for (var i = 0; i < 2; i++) await PushAsync(space.SpaceId, DockerfileApp($"{i}"), $"1.0.{i}");

        AppVariableModel Token(string value) => new() { Name = "TOKEN", Part = "worker", Value = value, IsSensitive = false };

        var first = await PublishPartsAsync(space, "1.0.0", [Api, Worker with { Name = "mailer" }]);
        await PublishPartsAsync(space, "1.0.1", [Api, Worker], variables: [Token("one")]);

        (await PublishPartsAsync(space, "1.0.0", null)).ReleaseId.ShouldBe(first.ReleaseId);
        (await PublishPartsAsync(space, "1.0.0", null, variables: [Token("one")])).ReleaseId.ShouldBe(first.ReleaseId, "sent back as it is");
        (await Should.ThrowAsync<ReleaseWithoutSettingsException>(() => PublishPartsAsync(space, "1.0.0", null, variables: [Token("two")]))).Missing.ShouldBe(ReleaseSettings.Variables);
        (await StoredForPartsAsync()).Single().Value.ShouldBe("one", "refused, nothing is stored");
    }
}
