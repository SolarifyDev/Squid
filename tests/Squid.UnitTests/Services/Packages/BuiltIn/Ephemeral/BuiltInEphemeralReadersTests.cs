using System.Linq;
using Microsoft.Extensions.Configuration;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution;
using Squid.Core.Services.DeploymentExecution.Lifecycle;
using Squid.Core.Services.DeploymentExecution.Lifecycle.Handlers;
using Squid.Core.Services.DeploymentExecution.Packages.Sources.BuiltIn;
using Squid.Core.Services.Deployments.ExternalFeeds.PackageVersion;
using Squid.Core.Services.Deployments.Release;
using Squid.Core.Services.Deployments.Validation;
using Squid.Core.Services.Deployments.Validation.Rules;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Packages.BuiltIn.Ephemeral;
using Squid.Core.Services.Packages.BuiltIn.Exceptions;
using Squid.Core.Settings.BuiltInFeed;
using Squid.Message.Constants;
using Squid.Message.Requests.Deployments.Release;

namespace Squid.UnitTests.Services.Packages.BuiltIn.Ephemeral;

/// <summary>Everything that reads a version whose file was removed after its deployments, and the handler that triggers the removal.</summary>
public class BuiltInEphemeralReadersTests
{
    private static readonly byte[] Zip = TestArchives.Zip(("index.html", "one"));

    private readonly FakeBuiltInPackageDataProvider _packages = new();
    private readonly InMemoryBlobStore _blobs = new();
    private readonly ExternalFeed _feed = new() { Id = 5, SpaceId = 1, FeedType = BuiltInFeed.FeedType };

    private BuiltInPackage SeedRemoved(string version = "1.0.0")
    {
        var row = _packages.Seed(_feed.Id, "Acme.Web", version, TestArchives.Sha256Of(Zip));

        row.DeleteAfterDeploy = true;
        row.BlobDeletedDate = DateTimeOffset.UtcNow;

        return row;
    }

    // === acquisition ===

    [Fact]
    public async Task StreamSource_OfARemovedVersion_SaysItIsNoLongerStored_WithoutOpeningTheStore()
    {
        SeedRemoved();

        var ex = await Should.ThrowAsync<BuiltInPackageNoLongerStoredException>(() => new BuiltInPackageFileStreamSource(_packages, new FakeBlobStoreRegistry(_blobs)).OpenAsync(_feed, "Acme.Web", "1.0.0", CancellationToken.None));

        ex.Message.ShouldContain("Upload the same file again as version 1.0.0");
    }

    [Fact]
    public async Task FetchSource_OfARemovedVersion_SaysItIsNoLongerStored()
    {
        SeedRemoved();

        await Should.ThrowAsync<BuiltInPackageNoLongerStoredException>(() => new BuiltInFeedPackageSource(_packages, new FakeBlobStoreRegistry(_blobs)).FetchAsync(_feed, "Acme.Web", "1.0.0", CancellationToken.None));
    }

    [Fact]
    public async Task VersionList_ForANewRelease_LeavesOutRemovedVersions()
    {
        SeedRemoved("1.0.0");
        _packages.Seed(_feed.Id, "Acme.Web", "1.0.1", "b");

        var versions = await new BuiltInPackageVersionStrategy(_packages).ListVersionsAsync(_feed, "Acme.Web", CancellationToken.None);

        versions.ShouldBe(["1.0.1"]);
    }

    [Fact]
    public void Mapper_CarriesTheFlagAndWhenTheFileWasRemoved()
    {
        var row = SeedRemoved();

        var dto = BuiltInPackageMapper.ToDto(row);

        dto.DeleteAfterDeploy.ShouldBeTrue();
        dto.BlobDeletedDate.ShouldBe(row.BlobDeletedDate);
    }

    // === deployment validation ===

    [Fact]
    public async Task ValidationRule_RefusesAReleaseWhosePackageIsNoLongerStored_OncePerVersion()
    {
        var state = new Mock<IBuiltInReleasePackageState>();
        state.Setup(s => s.ListNoLongerStoredAsync(9, It.IsAny<CancellationToken>())).ReturnsAsync([new BuiltInSelectionNoLongerStored { SelectionId = 1, ActionName = "a", PackageId = "Acme.Web", Version = "1.0.0" }, new BuiltInSelectionNoLongerStored { SelectionId = 2, ActionName = "b", PackageId = "Acme.Web", Version = "1.0.0" }]);
        var report = new DeploymentValidationReport();

        await new BuiltInPackageStoredValidationRule(state.Object).EvaluateAsync(new DeploymentValidationContext { ReleaseId = 9 }, report);

        report.IsValid.ShouldBeFalse();
        report.Issues.Single().Code.ShouldBe(DeploymentValidationIssueCode.PackageNoLongerStored);
        report.Issues.Single().Message.ShouldBe(BuiltInPackageNoLongerStoredException.Describe("Acme.Web", "1.0.0"));
    }

    [Fact]
    public async Task ValidationRule_PassesWhenEveryPackageIsStored_AtPrecheckAndCreate()
    {
        var rule = new BuiltInPackageStoredValidationRule(Mock.Of<IBuiltInReleasePackageState>(s => s.ListNoLongerStoredAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()) == Task.FromResult(new List<BuiltInSelectionNoLongerStored>())));
        var report = new DeploymentValidationReport();

        await rule.EvaluateAsync(new DeploymentValidationContext { ReleaseId = 9 }, report);

        report.IsValid.ShouldBeTrue();
        rule.Supports(DeploymentValidationStage.Precheck).ShouldBeTrue();
        rule.Supports(DeploymentValidationStage.Create).ShouldBeTrue();
    }

    [Fact]
    public void IssueCode_IsPinned()
    {
        ((int)DeploymentValidationIssueCode.PackageNoLongerStored).ShouldBe(11);
    }

    // === release detail ===

    [Fact]
    public async Task ReleaseDetail_MarksTheSelectionWhosePackageIsNoLongerStored_AndKeepsTheOthers()
    {
        var releases = new Mock<IReleaseDataProvider>();
        releases.Setup(r => r.GetReleaseByIdAsync(4, It.IsAny<CancellationToken>())).ReturnsAsync(new Squid.Core.Persistence.Entities.Deployments.Release { Id = 4, Version = "1.0.0" });
        var selections = new Mock<IReleaseSelectedPackageDataProvider>();
        selections.Setup(s => s.GetByReleaseIdAsync(4, It.IsAny<CancellationToken>())).ReturnsAsync([new ReleaseSelectedPackage { Id = 1, ReleaseId = 4, ActionName = "web", PackageReferenceName = "Acme.Web", Version = "1.0.0" }, new ReleaseSelectedPackage { Id = 2, ReleaseId = 4, ActionName = "api", PackageReferenceName = "Acme.Api", Version = "2.0.0" }]);
        var state = new Mock<IBuiltInReleasePackageState>();
        state.Setup(s => s.ListNoLongerStoredAsync(4, It.IsAny<CancellationToken>())).ReturnsAsync([new BuiltInSelectionNoLongerStored { SelectionId = 1, PackageId = "Acme.Web", Version = "1.0.0" }]);
        var context = new Mock<Mediator.Net.Context.IReceiveContext<GetReleaseDetailRequest>>();
        context.Setup(c => c.Message).Returns(new GetReleaseDetailRequest { ReleaseId = 4 });

        var response = await new Squid.Core.Handlers.RequestHandlers.Deployments.Release.GetReleaseDetailRequestHandler(releases.Object, selections.Object, state.Object).Handle(context.Object, CancellationToken.None);

        response.Data.SelectedPackages.Select(p => (p.ActionName, p.PackageNoLongerStored)).ShouldBe([("web", true), ("api", false)]);
    }

    // === the handler that triggers the removal ===

    public static TheoryData<string, bool> Events => new()
    {
        { nameof(DeploymentSucceededEvent), true },
        { nameof(DeploymentFailedEvent), true },
        { nameof(DeploymentCancelledEvent), true },
        { nameof(DeploymentPausedEvent), false },
        { nameof(DeploymentTimedOutEvent), false },
        { nameof(DeploymentStartingEvent), false }
    };

    private static DeploymentLifecycleEvent Build(string name)
    {
        var context = new DeploymentEventContext();

        return name switch
        {
            nameof(DeploymentSucceededEvent) => new DeploymentSucceededEvent(context),
            nameof(DeploymentFailedEvent) => new DeploymentFailedEvent(context),
            nameof(DeploymentCancelledEvent) => new DeploymentCancelledEvent(context),
            nameof(DeploymentPausedEvent) => new DeploymentPausedEvent(context),
            nameof(DeploymentTimedOutEvent) => new DeploymentTimedOutEvent(context),
            _ => new DeploymentStartingEvent(context)
        };
    }

    [Theory]
    [MemberData(nameof(Events))]
    public async Task Handler_ReleasesOnlyWhenTheDeploymentHasEnded_NeverOnAPause(string eventName, bool released)
    {
        var ephemeral = new Mock<IBuiltInEphemeralPackageService>();
        var handler = new EphemeralPackageCleanupHandler(ephemeral.Object);

        handler.Initialize(new DeploymentTaskContext { Deployment = new Deployment { Id = 12 } });

        await handler.HandleAsync(Build(eventName), CancellationToken.None);

        ephemeral.Verify(e => e.ReleaseAfterDeploymentAsync(12, It.IsAny<CancellationToken>()), released ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task Handler_WithoutALoadedDeployment_DoesNothing()
    {
        var ephemeral = new Mock<IBuiltInEphemeralPackageService>(MockBehavior.Strict);
        var handler = new EphemeralPackageCleanupHandler(ephemeral.Object);

        handler.Initialize(new DeploymentTaskContext());

        await handler.HandleAsync(new DeploymentFailedEvent(new DeploymentEventContext()), CancellationToken.None);
    }

    // === the backstop's grace period ===

    [Fact]
    public void Setting_DefaultsTo24Hours_AndIgnoresNonPositiveValues()
    {
        new BuiltInFeedSetting().EphemeralUnusedGrace.ShouldBe(TimeSpan.FromHours(24));
        new BuiltInFeedSetting { EphemeralUnusedGraceHours = 0 }.EphemeralUnusedGrace.ShouldBe(TimeSpan.FromHours(24));
        new BuiltInFeedSetting { EphemeralUnusedGraceHours = -3 }.EphemeralUnusedGrace.ShouldBe(TimeSpan.FromHours(24));
        new BuiltInFeedSetting { EphemeralUnusedGraceHours = 2 }.EphemeralUnusedGrace.ShouldBe(TimeSpan.FromHours(2));
    }

    [Fact]
    public void Setting_ReadsTheBuiltInFeedSection_AndKeepsTheDefaultWithoutOne()
    {
        // Renaming the section or the key silently drops an operator's override: pin both.
        var configured = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["BuiltInFeed:EphemeralUnusedGraceHours"] = "6" }).Build();

        new BuiltInFeedSetting(configured).EphemeralUnusedGraceHours.ShouldBe(6);
        new BuiltInFeedSetting(new ConfigurationBuilder().Build()).EphemeralUnusedGraceHours.ShouldBe(BuiltInFeedSetting.DefaultEphemeralUnusedGraceHours);
    }
}
