using System.Linq;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Squid.Core.Persistence;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Account;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Deployments.Channels;
using Squid.Core.Services.Deployments.ExternalFeeds;
using Squid.Core.Services.Deployments.ExternalFeeds.PackageVersion;
using Squid.Core.Services.Identity;
using Squid.Core.Services.ProjectTriggers;
using Squid.Core.Services.ProjectTriggers.Actions;
using Squid.Core.Services.ProjectTriggers.ExternalFeed;
using Squid.Core.Services.ProjectTriggers.Management;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Models.ProjectTriggers;
using Squid.Message.Requests.Deployments.ExternalFeed;

namespace Squid.UnitTests.Services.ProjectTriggers.ExternalFeedTests;

public class ExternalFeedTriggerTests
{
    private const int Actor = 41;
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    private readonly Mock<IExternalFeedPackageVersionService> _versions = new(MockBehavior.Strict);
    private readonly Mock<IExternalFeedDataProvider> _feeds = new(MockBehavior.Strict);
    private readonly Mock<IAuthorizationService> _auth = new(MockBehavior.Strict);
    private bool _feedAllowed = true;

    public ExternalFeedTriggerTests()
    {
        _auth.Setup(a => a.EnsurePermissionAsync(It.Is<PermissionCheckRequest>(r => r.UserId == Actor
                && r.Permission == Permission.FeedView && r.SpaceId == 1 && r.ProjectId == 1 && r.EnvironmentId == null),
                It.IsAny<CancellationToken>()))
            .Returns(() => _feedAllowed ? Task.CompletedTask
                : Task.FromException(new PermissionDeniedException(Permission.FeedView, "revoked")));
    }

    [Fact]
    public async Task Poll_BaselinesThenPreparesOnlyLatestMatchingVersionAndAllApplicableDependencies()
    {
        using var db = await SeedAsync();
        var trigger = Trigger(db);
        var definition = Definition();
        ReturnVersions("event", "1.0.0");

        var initial = await PollAndEvaluate(trigger, definition, null, Now);

        initial.Occurrences.ShouldBeEmpty();
        EvidenceVersion(initial.NextCursor).ShouldBe("1.0.0");
        initial.NextDueAt.ShouldBe(Now.AddMinutes(1));
        _versions.Verify(v => v.ReadCompleteVersionsAsync(6, "event", It.IsAny<CancellationToken>()), Times.Once);
        _versions.VerifyNoOtherCalls();
        ReturnVersions("event", "1.2.0", "latest", "3.0.0", "1.10.0", "1.9.0", "1.10.0");
        ReturnVersions("web", "1.8.0", "1.0.0");

        var result = await PollAndEvaluate(trigger, definition, initial.NextCursor, Now.AddMinutes(1));

        result.Occurrences.Count.ShouldBe(1);
        EvidenceVersion(result.NextCursor).ShouldBe("1.10.0");
        result.NextDueAt.ShouldBe(Now.AddMinutes(2));
        var occurrence = result.Occurrences.Single();
        EvidenceVersion(occurrence.EvidenceJson).ShouldBe("1.10.0");
        occurrence.EvidenceJson.ShouldContain("\"ActionName\":\"Observed\"");
        result.NextCursor.ShouldNotContain("ActionName");
        var plan = occurrence.Action;
        plan.ChannelId.ShouldBe(2);
        plan.SelectedPackages.Select(p => (p.ActionName, p.PackageReferenceName, p.FeedId, p.Version))
            .ShouldBe(new[] { ("Install", "web", 6, "1.8.0"), ("Observed", "event", 6, "1.10.0") });
        plan.ExternalFeedChanges.Select(p => (p.ActionName, p.PackageReferenceName, p.Version))
            .ShouldBe(new[] { ("Observed", "event", "1.10.0") });
        plan.PackageReferenceFingerprint.ShouldNotBeNullOrWhiteSpace();
        await Resolver(db).ValidateAsync(definition, plan, default);
        _versions.Verify(v => v.ReadCompleteVersionsAsync(6, "event", It.IsAny<CancellationToken>()), Times.Exactly(2));
        _versions.Verify(v => v.ReadCompleteVersionsAsync(6, "web", It.IsAny<CancellationToken>()), Times.Once);
        _versions.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task EnrichHistoryItem_ExposesDiscoveredPackagesForBothEvidenceShapes()
    {
        using var db = await SeedAsync();
        var trigger = Trigger(db);
        var current = new ProjectTriggerRunDto
        {
            TriggerType = ProjectTriggerTypes.ExternalFeed,
            ActionType = ProjectTriggerActions.CreateRelease
        };

        trigger.EnrichHistoryItem(current,
            """{"Sources":[{"Identity":"A","Version":"1.2.0","ActionName":"Install","PackageReferenceName":"web","FeedId":6,"PackageId":"acme/web"},{"Identity":"B","Version":null,"ActionName":"Unversioned"}]}""",
            null);

        var package = current.DiscoveredPackages.ShouldHaveSingleItem();
        package.ActionName.ShouldBe("Install");
        package.PackageReferenceName.ShouldBe("web");
        package.PackageId.ShouldBe("acme/web");
        package.FeedId.ShouldBe(6);
        package.Version.ShouldBe("1.2.0");

        var legacy = new ProjectTriggerRunDto();
        trigger.EnrichHistoryItem(legacy, """{"Identity":"A","Version":"1.0.0"}""", null);

        var legacyPackage = legacy.DiscoveredPackages.ShouldHaveSingleItem();
        legacyPackage.Version.ShouldBe("1.0.0");
        legacyPackage.ActionName.ShouldBeNull();
        legacyPackage.FeedId.ShouldBeNull();
    }

    [Theory]
    [InlineData("1.9.0", "1.9.0")]
    [InlineData("1.9.0", "1.8.0")]
    [InlineData("1.9.0", "v1.9.0")]
    [InlineData("1.9.0", null)]
    [InlineData("1.9.0-rc.10", "1.9.0-rc.2")]
    public async Task NoChangeOlderEquivalentOrEmptyVersions_PreserveCursorWithoutPreparing(string baseline, string candidate)
    {
        using var db = await SeedAsync();
        if (baseline.Contains("-rc."))
        {
            var rule = await db.Set<ChannelVersionRule>().SingleAsync();
            rule.PreReleaseTag = @"^rc\.\d+$";
            await db.SaveChangesAsync();
        }

        var trigger = Trigger(db);
        ReturnVersions("event", baseline);
        var initial = await PollAndEvaluate(trigger, Definition(), null, Now);
        EvidenceVersion(initial.NextCursor).ShouldBe(baseline);
        ReturnVersions("event", candidate == null ? [] : [candidate]);

        var result = await PollAndEvaluate(trigger, Definition(), initial.NextCursor, Now.AddMinutes(1));

        result.Occurrences.ShouldBeEmpty();
        result.NextCursor.ShouldBe(initial.NextCursor);
        result.NextDueAt.ShouldBe(Now.AddMinutes(2));
        _versions.Verify(v => v.ReadCompleteVersionsAsync(6, "event", It.IsAny<CancellationToken>()), Times.Exactly(2));
        _versions.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task EmptyBaseline_FirstMatchingVersionCreatesOccurrence_AndCommittedCursorSuppressesDuplicate()
    {
        using var db = await SeedAsync();
        var trigger = Trigger(db);
        ReturnVersions("event", "latest", "3.0.0");
        var initial = await PollAndEvaluate(trigger, Definition(), null, Now);
        initial.Occurrences.ShouldBeEmpty();
        EvidenceVersion(initial.NextCursor).ShouldBeNull();
        ReturnVersions("event", "1.1.0");
        ReturnVersions("web", "1.0.0");

        var result = await PollAndEvaluate(trigger, Definition(), initial.NextCursor, Now.AddMinutes(1));
        result.Occurrences.Count.ShouldBe(1);
        var duplicate = await PollAndEvaluate(trigger, Definition(), result.NextCursor, Now.AddMinutes(2));

        duplicate.Occurrences.ShouldBeEmpty();
        duplicate.NextCursor.ShouldBe(result.NextCursor);
        _versions.Verify(v => v.ReadCompleteVersionsAsync(6, "web", It.IsAny<CancellationToken>()), Times.Once);
        _versions.Verify(v => v.ReadCompleteVersionsAsync(6, "event", It.IsAny<CancellationToken>()), Times.Exactly(3));
        _versions.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AutomaticSelections_WithoutPrereleaseRules_UseStableVersionsForWatchedAndOtherPackages()
    {
        using var db = await SeedAsync();
        var trigger = Trigger(db);
        ReturnVersions("event", "1.0.0");
        var baseline = await PollAndEvaluate(trigger, Definition(), null, Now);
        ReturnVersions("event", "1.9.0-beta.1", "1.2.0");
        ReturnVersions("web", "1.8.0-rc.1", "1.1.0");

        var result = await PollAndEvaluate(trigger, Definition(), baseline.NextCursor, Now.AddMinutes(1));

        EvidenceVersion(result.NextCursor).ShouldBe("1.2.0");
        result.Occurrences.Single().Action.SelectedPackages.Select(p => p.Version).ShouldBe(["1.1.0", "1.2.0"], ignoreOrder: true);
    }

    [Fact]
    public async Task UnversionedWatchedSource_BlocksTheReleaseUntilBothSourcesHaveVersions()
    {
        using var db = await SeedAsync();
        var rule = await db.Set<ChannelVersionRule>().SingleAsync();
        rule.ActionNames = "Observed";
        await db.SaveChangesAsync();
        var trigger = Trigger(db);
        var definition = MultipleDefinition();
        ReturnVersions("event", "1.0.0");
        ReturnVersions("web", "latest");
        var baseline = await PollAndEvaluate(trigger, definition, null, Now);
        ReturnVersions("event", "1.1.0");

        await Should.ThrowAsync<TriggerActionRejectedException>(() =>
            PollAndEvaluate(trigger, definition, baseline.NextCursor, Now.AddMinutes(1)));

        ReturnVersions("web", "1.2.0");
        var retry = await PollAndEvaluate(trigger, definition, baseline.NextCursor, Now.AddMinutes(2));
        retry.Occurrences.Single().Action.SelectedPackages.Select(p => p.Version).ShouldBe(["1.1.0", "1.2.0"], ignoreOrder: true);
    }

    [Fact]
    public async Task ChannelActionAndPrereleaseRules_FilterBeforeChoosingLatest()
    {
        using var db = await SeedAsync();
        var rule = await db.Set<ChannelVersionRule>().SingleAsync();
        rule.ActionNames = "Observed";
        rule.PreReleaseTag = "^rc\\.\\d+$";
        await db.SaveChangesAsync();
        var trigger = Trigger(db);
        ReturnVersions("event", "1.5.0-rc.2", "1.5.0-rc.10", "1.9.0-beta.1", "2.0.0-rc.20", "latest");

        var result = await PollAndEvaluate(trigger, Definition(), null, Now);

        result.Occurrences.ShouldBeEmpty();
        EvidenceVersion(result.NextCursor).ShouldBe("1.5.0-rc.10");
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{\"schemaVersion\":2,\"channelId\":2,\"actionName\":\"Observed\",\"packageReferenceName\":\"event\"}")]
    [InlineData("{\"schemaVersion\":1,\"channelId\":0,\"actionName\":\"Observed\",\"packageReferenceName\":\"event\"}")]
    [InlineData("{\"schemaVersion\":1,\"channelId\":\"2\",\"actionName\":\"Observed\",\"packageReferenceName\":\"event\"}")]
    [InlineData("{\"schemaVersion\":1,\"channelId\":2,\"actionName\":\" \",\"packageReferenceName\":\"event\"}")]
    [InlineData("{\"schemaVersion\":1,\"channelId\":2,\"actionName\":\"Observed\"}")]
    [InlineData("{\"schemaVersion\":1,\"channelId\":2,\"actionName\":\"Observed\",\"packageReferenceName\":null}")]
    [InlineData("{\"schemaVersion\":1,\"channelId\":2,\"actionName\":\"Observed\",\"packageReferenceName\":\"event\",\"feedId\":6}")]
    [InlineData("{\"schemaVersion\":1,\"channelId\":2,\"channelId\":3,\"actionName\":\"Observed\",\"packageReferenceName\":\"event\"}")]
    public async Task InvalidConfiguration_IsRejectedBeforeAnyDependencyAccess(string json)
    {
        using var db = await SeedAsync();
        var trigger = Trigger(db);
        var definition = Definition() with { ConfigurationJson = json };

        await Should.ThrowAsync<ArgumentException>(() => trigger.ValidateAsync(definition, default));
        await Should.ThrowAsync<ArgumentException>(() => trigger.PollAsync(definition, null, Now, default));

        _auth.VerifyNoOtherCalls();
        _feeds.VerifyNoOtherCalls();
        _versions.VerifyNoOtherCalls();
    }

    // Detail validation is shape-only: a reader with ProjectView but no FeedView must be able to open the trigger, and no registry work happens.
    [Fact]
    public async Task DetailValidation_DoesNotNeedFeedViewOrTouchTheFeed()
    {
        using var db = await SeedAsync();
        var trigger = Trigger(db);
        _feedAllowed = false;

        (await trigger.ValidateAsync(Definition(), default)).ChannelId.ShouldBe(2);

        _auth.VerifyNoOtherCalls();
        _feeds.VerifyNoOtherCalls();
        _versions.VerifyNoOtherCalls();
    }

    // A Helm OCI reference cannot be listed from index.yaml; the write is rejected instead of saving a trigger that fails every poll.
    [Fact]
    public async Task WritingAHelmOciFeed_IsRejectedWithAnActionableReason()
    {
        using var db = await SeedAsync("Helm", "oci://registry.example.com/charts");
        var trigger = Trigger(db);

        var error = await Should.ThrowAsync<ArgumentException>(() => trigger.ValidateForWriteAsync(Definition(), default));

        error.Message.ShouldContain("Container Registry feed");
    }

    // Only the OCI address is refused: an HTTP(S) Helm repository keeps working on write exactly as it did before.
    [Fact]
    public async Task WritingAnHttpHelmFeed_IsAccepted()
    {
        using var db = await SeedAsync("Helm", "https://charts.example.com/feed");
        var trigger = Trigger(db);

        await trigger.ValidateForWriteAsync(Definition(), default);

        _versions.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task WritingWithAnUnwatchedDynamicSibling_DoesNotQueryVersions()
    {
        using var db = await SeedAsync();
        AddAction(db, 15, "Dynamic", "#{Package.Id}");
        await db.SaveChangesAsync();
        var trigger = Trigger(db);

        await trigger.ValidateForWriteAsync(Definition(), default);

        _versions.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("Observed", "missing")]
    [InlineData("OtherChannel", "excluded")]
    [InlineData("Disabled", "disabled")]
    public async Task MissingOrInapplicableReference_IsRejectedWithoutVersionQuery(string action, string reference)
    {
        using var db = await SeedAsync();
        var trigger = Trigger(db);
        var definition = Definition(action, reference);

        await Should.ThrowAsync<ArgumentException>(() => trigger.ValidateForWriteAsync(definition, default));
        await Should.ThrowAsync<ArgumentException>(() => trigger.PollAsync(definition, null, Now, default));
        _feeds.VerifyNoOtherCalls();
        _versions.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("NuGet", "https://example.invalid/feed", 1)]
    [InlineData("Docker", "file:///tmp/registry", 1)]
    [InlineData("Helm", "https://example.invalid/feed", 99)]
    [InlineData(null, "https://example.invalid/feed", 1)]
    public async Task UnsupportedInvalidOrCrossSpaceProviderFeed_IsRejected(string type, string uri, int space)
    {
        using var db = await SeedAsync();
        var trigger = Trigger(db);
        _feeds.Setup(f => f.GetFeedByIdAsync(6, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Squid.Core.Persistence.Entities.Deployments.ExternalFeed { Id = 6, SpaceId = space, FeedType = type, FeedUri = uri });

        await Should.ThrowAsync<ArgumentException>(() => trigger.PollAsync(Definition(), null, Now, default));

        _versions.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CrossSpaceBoundFeed_IsRejectedByRealResolverBeforeProviderAccess()
    {
        using var db = await SeedAsync();
        (await db.Set<ExternalFeed>().SingleAsync()).SpaceId = 99;
        await db.SaveChangesAsync();
        var trigger = Trigger(db);

        await Should.ThrowAsync<TriggerActionRejectedException>(() => trigger.PollAsync(Definition(), null, Now, default));

        _feeds.VerifyNoOtherCalls();
        _versions.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task RevokedFeedPermission_PreventsPollingAndEvaluation()
    {
        using var db = await SeedAsync();
        var trigger = Trigger(db);
        ReturnVersions("event", "1.0.0");
        var observation = await trigger.PollAsync(Definition(), null, Now, default);
        _feedAllowed = false;

        await Should.ThrowAsync<PermissionDeniedException>(() => trigger.PollAsync(Definition(), null, Now, default));
        await Should.ThrowAsync<PermissionDeniedException>(() => trigger.EvaluateAsync(Definition(), observation, null, default));

        _feeds.Verify(f => f.GetFeedByIdAsync(6, It.IsAny<CancellationToken>()), Times.Once);
        _versions.Verify(v => v.ReadCompleteVersionsAsync(6, "event", It.IsAny<CancellationToken>()), Times.Once);
        _versions.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task StrictPollingFailure_PropagatesAndDoesNotEstablishBaseline()
    {
        using var db = await SeedAsync();
        var trigger = Trigger(db);
        _versions.Setup(v => v.ReadCompleteVersionsAsync(6, "event", It.IsAny<CancellationToken>()))
            .ReturnsAsync(FeedVersionListing.Failed([], "Registry unavailable"));

        var error = await Should.ThrowAsync<InvalidOperationException>(() => trigger.PollAsync(Definition(), null, Now, default));
        error.Message.ShouldContain("Registry unavailable");
        ReturnVersions("event", "1.0.0");
        var retry = await PollAndEvaluate(trigger, Definition(), null, Now.AddMinutes(1));

        retry.Occurrences.ShouldBeEmpty();
        EvidenceVersion(retry.NextCursor).ShouldBe("1.0.0");
        _versions.Verify(v => v.ReadCompleteVersionsAsync(6, "event", It.IsAny<CancellationToken>()), Times.Exactly(2));
        _versions.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PrepareFailure_PropagatesAndSameObservationCanBeRetried(bool queryFails)
    {
        using var db = await SeedAsync();
        var trigger = Trigger(db);
        ReturnVersions("event", "1.0.0");
        var baseline = await PollAndEvaluate(trigger, Definition(), null, Now);
        ReturnVersions("event", "1.1.0");
        var observation = await trigger.PollAsync(Definition(), baseline.NextCursor, Now.AddMinutes(1), default);
        ReturnVersions("web", "3.0.0");
        if (queryFails)
            _versions.Setup(v => v.ReadCompleteVersionsAsync(6, "web", It.IsAny<CancellationToken>()))
                .ReturnsAsync(FeedVersionListing.Failed([], "Dependency feed unavailable"));

        var error = await Should.ThrowAsync<TriggerActionRejectedException>(() => trigger.EvaluateAsync(Definition(), observation, baseline.NextCursor, default));
        if (queryFails) error.Message.ShouldContain("Dependency feed unavailable");
        ReturnVersions("web", "1.0.0");
        var retry = await trigger.EvaluateAsync(Definition(), observation, baseline.NextCursor, default);

        retry.Occurrences.Count.ShouldBe(1);
        EvidenceVersion(retry.NextCursor).ShouldBe("1.1.0");
        retry.Occurrences.Single().Action.PackageReferenceFingerprint.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task OccurrenceKey_IsStableAcrossReplayTimeOrderingAndConfigurationCasing_ButChangesForNewVersion()
    {
        using var db = await SeedAsync();
        var trigger = Trigger(db);
        ReturnVersions("event", "1.0.0");
        var baseline = await PollAndEvaluate(trigger, Definition(), null, Now);
        ReturnVersions("web", "1.0.0");
        ReturnVersions("event", "1.2.0", "1.1.0");
        var first = await PollAndEvaluate(trigger, Definition(), baseline.NextCursor, Now.AddMinutes(1));
        ReturnVersions("event", "1.1.0", "1.2.0", "1.2.0");
        var replay = await PollAndEvaluate(Trigger(db), Definition("observed", "EVENT"), baseline.NextCursor, Now.AddHours(1));

        var key = first.Occurrences.Single().OccurrenceKey;
        replay.Occurrences.Single().OccurrenceKey.ShouldBe(key);
        replay.NextCursor.ShouldBe(first.NextCursor);
        ReturnVersions("event", "1.3.0");
        var newer = await PollAndEvaluate(trigger, Definition(), first.NextCursor, Now.AddHours(2));
        newer.Occurrences.Single().OccurrenceKey.ShouldNotBe(key);
    }

    [Fact]
    public async Task ChangedPackageBinding_EstablishesNewBaselineInsteadOfComparingUnrelatedVersions()
    {
        using var db = await SeedAsync();
        var trigger = Trigger(db);
        ReturnVersions("event", "1.0.0");
        var baseline = await PollAndEvaluate(trigger, Definition(), null, Now);
        var property = await db.Set<DeploymentActionProperty>()
            .SingleAsync(p => p.ActionId == 11 && p.PropertyName == SpecialVariables.Action.PackageId);
        property.PropertyValue = "replacement";
        await db.SaveChangesAsync();
        ReturnVersions("replacement", "1.9.0");

        var result = await PollAndEvaluate(trigger, Definition(reference: "replacement"), baseline.NextCursor, Now.AddMinutes(1));

        result.Occurrences.ShouldBeEmpty();
        result.NextCursor.ShouldNotBe(baseline.NextCursor);
        EvidenceVersion(result.NextCursor).ShouldBe("1.9.0");
        _versions.Verify(v => v.ReadCompleteVersionsAsync(6, "event", It.IsAny<CancellationToken>()), Times.Once);
        _versions.Verify(v => v.ReadCompleteVersionsAsync(6, "replacement", It.IsAny<CancellationToken>()), Times.Once);
        _versions.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("source")]
    [InlineData("identity")]
    [InlineData("invalid-version")]
    [InlineData("channel-version")]
    public async Task InvalidObservation_IsRejectedBeforePreparing(string change)
    {
        using var db = await SeedAsync();
        var trigger = Trigger(db);
        ReturnVersions("event", "1.0.0");
        var observation = await trigger.PollAsync(Definition(), null, Now, default);
        if (change == "source") observation = observation with { SourceKey = "other-source" };
        else
        {
            using var document = JsonDocument.Parse(observation.EvidenceJson);
            observation = observation with
            {
                EvidenceJson = JsonSerializer.Serialize(new
                {
                    Identity = change == "identity" ? "other-package" : document.RootElement.GetProperty("Identity").GetString(),
                    Version = change == "invalid-version" ? "latest" : change == "channel-version" ? "3.0.0" : "1.0.0"
                })
            };
        }

        await Should.ThrowAsync<InvalidOperationException>(() => trigger.EvaluateAsync(Definition(), observation, null, default));

        _versions.Verify(v => v.ReadCompleteVersionsAsync(6, "event", It.IsAny<CancellationToken>()), Times.Once);
        _versions.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ReleasePreparationReusesTheWatchedListingForAnUnwatchedReferenceToTheSamePackage()
    {
        using var db = await SeedAsync();
        AddAction(db, 14, "Dependency", "event");
        await db.SaveChangesAsync();
        var trigger = Trigger(db);
        var definition = Definition();
        ReturnVersions("event", "1.0.0");
        var baseline = await PollAndEvaluate(trigger, definition, null, Now);
        ReturnVersions("event", "1.1.0");
        ReturnVersions("web", "1.0.0");

        var result = await PollAndEvaluate(trigger, definition, baseline.NextCursor, Now.AddMinutes(1));

        var plan = result.Occurrences.ShouldHaveSingleItem().Action;
        plan.SelectedPackages.Single(p => p.ActionName == "Dependency").Version.ShouldBe("1.1.0");
        _versions.Verify(v => v.ReadCompleteVersionsAsync(6, "event", It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task MultipleSources_AnyChangesProduceOneOccurrenceWithAllLatestVersions(bool eventChanges, bool webChanges)
    {
        using var db = await SeedAsync();
        AddAction(db, 14, "Dependency", "dependency");
        await db.SaveChangesAsync();
        var trigger = Trigger(db);
        var definition = MultipleDefinition();
        (await trigger.ValidateAsync(definition, default)).ChannelId.ShouldBe(2);
        ReturnVersions("event", "1.0.0");
        ReturnVersions("web", "1.0.0");
        var baseline = await PollAndEvaluate(trigger, definition, null, Now);
        baseline.Occurrences.ShouldBeEmpty();
        baseline.NextDueAt.ShouldBe(Now.AddMinutes(1));
        ReturnVersions("event", eventChanges ? "1.2.0" : "1.0.0");
        ReturnVersions("web", webChanges ? "1.3.0" : "1.0.0");
        ReturnVersions("dependency", "1.4.0");

        var result = await PollAndEvaluate(trigger, definition, baseline.NextCursor, Now.AddMinutes(1));

        result.Occurrences.Count.ShouldBe(1);
        result.NextDueAt.ShouldBe(Now.AddMinutes(2));
        var occurrence = result.Occurrences.Single();
        occurrence.Action.SelectedPackages.OrderBy(p => p.ActionName).Select(p => (p.ActionName, p.Version)).ShouldBe(new[]
        {
            ("Dependency", "1.4.0"), ("Install", webChanges ? "1.3.0" : "1.0.0"),
            ("Observed", eventChanges ? "1.2.0" : "1.0.0")
        });
        occurrence.Action.ExternalFeedChanges.Select(p => p.ActionName).OrderBy(n => n)
            .ShouldBe(new[] { webChanges ? "Install" : null, eventChanges ? "Observed" : null }.Where(n => n != null));
        occurrence.Action.PackageReferenceFingerprint.ShouldNotBeNullOrWhiteSpace();
        await Resolver(db).ValidateAsync(definition, occurrence.Action, default);
        var duplicate = await PollAndEvaluate(trigger, definition, result.NextCursor, Now.AddMinutes(2));
        duplicate.Occurrences.ShouldBeEmpty();
        duplicate.NextCursor.ShouldBe(result.NextCursor);
        _versions.Verify(v => v.ReadCompleteVersionsAsync(6, "dependency", It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task MultipleSources_ReorderingAndCasingPreserveCursorEvidenceAndKey()
    {
        using var db = await SeedAsync();
        var trigger = Trigger(db);
        ReturnVersions("event", "1.0.0");
        ReturnVersions("web", "1.0.0");
        var baseline = await PollAndEvaluate(trigger, MultipleDefinition(), null, Now);
        ReturnVersions("event", "1.2.0");
        var first = await PollAndEvaluate(trigger, MultipleDefinition(), baseline.NextCursor, Now.AddMinutes(1));
        var reordered = MultipleDefinition(("install", "WEB"), ("observed", "EVENT"));

        var replay = await PollAndEvaluate(trigger, reordered, baseline.NextCursor, Now.AddHours(1));
        replay.NextCursor.ShouldBe(first.NextCursor);
        replay.Occurrences.Single().OccurrenceKey.ShouldBe(first.Occurrences.Single().OccurrenceKey);
        replay.Occurrences.Single().EvidenceJson.ShouldBe(first.Occurrences.Single().EvidenceJson);
        var committed = await PollAndEvaluate(trigger, reordered, first.NextCursor, Now.AddHours(2));
        committed.Occurrences.ShouldBeEmpty();
        committed.NextCursor.ShouldBe(first.NextCursor);
    }

    [Fact]
    public async Task MultipleSources_PartialPollFailureLeavesCursorAvailableForRetry()
    {
        using var db = await SeedAsync();
        var trigger = Trigger(db);
        var definition = MultipleDefinition();
        ReturnVersions("event", "1.0.0");
        ReturnVersions("web", "1.0.0");
        var baseline = await PollAndEvaluate(trigger, definition, null, Now);
        ReturnVersions("event", "1.2.0");
        _versions.Setup(v => v.ReadCompleteVersionsAsync(6, "web", It.IsAny<CancellationToken>()))
            .ReturnsAsync(FeedVersionListing.Failed([], "Second feed unavailable"));

        var error = await Should.ThrowAsync<InvalidOperationException>(() => trigger.PollAsync(definition,
            baseline.NextCursor, Now.AddMinutes(1), default));
        error.Message.ShouldContain("Second feed unavailable");
        ReturnVersions("web", "1.0.0");
        var retry = await PollAndEvaluate(trigger, definition, baseline.NextCursor, Now.AddMinutes(2));

        retry.Occurrences.Count.ShouldBe(1);
        retry.Occurrences.Single().Action.SelectedPackages.Single(p => p.ActionName == "Observed").Version.ShouldBe("1.2.0");
    }

    [Fact]
    public async Task MultipleSources_HighWaterMarksDoNotRegressWhilePlanUsesCurrentLatest()
    {
        using var db = await SeedAsync();
        var trigger = Trigger(db);
        var definition = MultipleDefinition();
        ReturnVersions("event", "1.5.0");
        ReturnVersions("web", "1.0.0");
        var baseline = await PollAndEvaluate(trigger, definition, null, Now);
        ReturnVersions("event", "1.2.0");
        ReturnVersions("web", "1.1.0");

        var result = await PollAndEvaluate(trigger, definition, baseline.NextCursor, Now.AddMinutes(1));

        result.Occurrences.Count.ShouldBe(1);
        result.Occurrences.Single().Action.SelectedPackages.Single(p => p.ActionName == "Observed").Version.ShouldBe("1.2.0");
        result.Occurrences.Single().Action.ExternalFeedChanges.Select(p => p.ActionName).ShouldBe(new[] { "Install" });
        using var cursor = JsonDocument.Parse(result.NextCursor);
        cursor.RootElement.GetProperty("Sources").EnumerateArray().Select(s => s.GetProperty("Version").GetString())
            .OrderBy(v => v).ShouldBe(new[] { "1.1.0", "1.5.0" });
        ReturnVersions("event", "1.4.0");
        var older = await PollAndEvaluate(trigger, definition, result.NextCursor, Now.AddMinutes(2));
        older.Occurrences.ShouldBeEmpty();
        older.NextCursor.ShouldBe(result.NextCursor);
        ReturnVersions("event");
        var empty = await PollAndEvaluate(trigger, definition, older.NextCursor, Now.AddMinutes(3));
        empty.Occurrences.ShouldBeEmpty();
        empty.NextCursor.ShouldBe(result.NextCursor);
    }

    [Fact]
    public async Task MultipleSources_NewBindingOnlyBaselinesWhileExistingSourceCanStillTrigger()
    {
        using var db = await SeedAsync();
        var trigger = Trigger(db);
        ReturnVersions("event", "1.0.0");
        var initial = await PollAndEvaluate(trigger, MultipleDefinition(("Observed", "event")), null, Now);
        ReturnVersions("web", "1.8.0");

        var expanded = await PollAndEvaluate(trigger, MultipleDefinition(), initial.NextCursor, Now.AddMinutes(1));
        expanded.Occurrences.ShouldBeEmpty();
        ReturnVersions("event", "1.1.0");
        var changed = await PollAndEvaluate(trigger, MultipleDefinition(), expanded.NextCursor, Now.AddMinutes(2));
        changed.Occurrences.Count.ShouldBe(1);
        var property = await db.Set<DeploymentActionProperty>()
            .SingleAsync(p => p.ActionId == 10 && p.PropertyName == SpecialVariables.Action.PackageId);
        property.PropertyValue = "replacement";
        await db.SaveChangesAsync();
        ReturnVersions("replacement", "1.9.0");
        var rebound = MultipleDefinition(("Observed", "event"), ("Install", "replacement"));
        var reboundBaseline = await PollAndEvaluate(trigger, rebound, changed.NextCursor, Now.AddMinutes(3));
        reboundBaseline.Occurrences.ShouldBeEmpty();
        ReturnVersions("event", "1.2.0");
        var occurrence = await PollAndEvaluate(trigger, rebound, reboundBaseline.NextCursor, Now.AddMinutes(4));
        occurrence.Occurrences.Count.ShouldBe(1);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[null]")]
    [InlineData("[{\"actionName\":\"Observed\",\"packageReferenceName\":\"event\",\"feedId\":6}]")]
    [InlineData("[{\"actionName\":\"Observed\",\"packageReferenceName\":null}]")]
    [InlineData("[{\"actionName\":\" \",\"packageReferenceName\":\"event\"}]")]
    [InlineData("[{\"actionName\":\"Observed\"}]")]
    [InlineData("[{\"actionName\":\"Observed\",\"packageReferenceName\":\"event\"},{\"actionName\":\"observed\",\"packageReferenceName\":\"EVENT\"}]")]
    public async Task MultipleSources_InvalidConfigurationIsRejectedBeforeDependencies(string sources)
    {
        using var db = await SeedAsync();
        var trigger = Trigger(db);
        var definition = Definition() with { ConfigurationJson = "{\"schemaVersion\":1,\"channelId\":2,\"sources\":" + sources + "}" };
        await Should.ThrowAsync<ArgumentException>(() => trigger.ValidateAsync(definition, default));
        await Should.ThrowAsync<ArgumentException>(() => trigger.PollAsync(definition, null, Now, default));
        _auth.VerifyNoOtherCalls();
        _feeds.VerifyNoOtherCalls();
        _versions.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("actionName")]
    [InlineData("packageReferenceName")]
    public async Task MultipleSources_TopLevelBindingsAreMutuallyExclusive(string field)
    {
        using var db = await SeedAsync();
        var trigger = Trigger(db);
        var definition = MultipleDefinition();
        definition = definition with { ConfigurationJson = definition.ConfigurationJson.Replace("\"sources\":", "\"" + field + "\":\"value\",\"sources\":") };
        await Should.ThrowAsync<ArgumentException>(() => trigger.ValidateAsync(definition, default));
        _auth.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task MultipleSources_MoreThan100SourcesAreRejected()
    {
        using var db = await SeedAsync();
        var trigger = Trigger(db);
        var definition = MultipleDefinition(Enumerable.Range(0, 101).Select(i => ("Action" + i, "package")).ToArray());
        await Should.ThrowAsync<ArgumentException>(() => trigger.ValidateAsync(definition, default));
        _auth.VerifyNoOtherCalls();
    }

    private static ProjectTriggerDefinition MultipleDefinition(params (string Action, string Reference)[] sources) =>
        Definition() with
        {
            ConfigurationJson = JsonSerializer.Serialize(new
            {
                schemaVersion = 1, channelId = 2,
                sources = (sources.Length == 0 ? [("Observed", "event"), ("Install", "web")] : sources)
                    .Select(s => new { actionName = s.Item1, packageReferenceName = s.Item2 })
            })
        };

    private static ProjectTriggerDefinition Definition(string action = "Observed", string reference = "event") =>
        new(1, 1, ProjectTriggerTypes.ExternalFeed, ProjectTriggerActions.CreateRelease,
            JsonSerializer.Serialize(new { schemaVersion = 1, channelId = 2, actionName = action, packageReferenceName = reference }));

    private static string EvidenceVersion(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("Version").GetString();
    }

    private static async Task<TriggerEvaluation> PollAndEvaluate(ExternalFeedTriggerHandler trigger, ProjectTriggerDefinition definition,
        string cursor, DateTimeOffset now)
    {
        var observation = await trigger.PollAsync(definition, cursor, now, default);
        observation.SourceKey.ShouldBe("external-feed");
        observation.ObservedAt.ShouldBe(now);
        return await trigger.EvaluateAsync(definition, observation, cursor, default);
    }

    private void ReturnVersions(string package, params string[] versions) =>
        _versions.Setup(v => v.ReadCompleteVersionsAsync(6, package, It.IsAny<CancellationToken>()))
            .ReturnsAsync(FeedVersionListing.Of(versions.ToList()));

    private ExternalFeedTriggerHandler Trigger(SquidDbContext db)
    {
        _feeds.Setup(f => f.GetFeedByIdAsync(6, It.IsAny<CancellationToken>()))
            .ReturnsAsync(db.Set<ExternalFeed>().Local.Single());
        return new ExternalFeedTriggerHandler(Resolver(db), _feeds.Object, _versions.Object);
    }

    private TriggerReleasePackageResolver Resolver(SquidDbContext db)
    {
        var repository = new EfRepository(db);
        return new TriggerReleasePackageResolver(new TriggerActionDataProvider(repository), _versions.Object,
            new ChannelVersionRuleDataProvider(repository), new ChannelVersionRuleValidator(), new TestUser(),
            new ProjectTriggerAccess(new ProjectTriggerDataProvider(repository, db), _auth.Object));
    }

    private sealed class TestUser : ICurrentUser
    {
        public int? Id => Actor;
        public bool IsInternal => false;
        public string Name => "Trigger actor";
    }

    private static async Task<SquidDbContext> SeedAsync(string feedType = "Docker", string feedUri = "https://example.invalid/feed")
    {
        var options = new DbContextOptionsBuilder<SquidDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString(), b => b.EnableNullChecks(false)).Options;
        var db = new SquidDbContext(options);
        db.AddRange(new UserAccount { Id = Actor }, new Project { Id = 1, SpaceId = 1, DeploymentProcessId = 3 },
            new Channel { Id = 2, SpaceId = 1, ProjectId = 1 }, new DeploymentProcess { Id = 3, SpaceId = 1, ProjectId = 1 },
            new DeploymentStep { Id = 4, ProcessId = 3 },
            new Squid.Core.Persistence.Entities.Deployments.ExternalFeed { Id = 6, SpaceId = 1, FeedType = feedType, FeedUri = feedUri },
            new ChannelVersionRule { ChannelId = 2, VersionRange = "[1.0,2.0)" });
        AddAction(db, 10, "Install", "web");
        AddAction(db, 11, "Observed", "event");
        AddAction(db, 12, "OtherChannel", "excluded");
        db.Add(new ActionChannel { ActionId = 12, ChannelId = 42 });
        AddAction(db, 13, "Disabled", "disabled");
        db.Set<DeploymentAction>().Local.Single(a => a.Id == 13).IsDisabled = true;
        await db.SaveChangesAsync();
        return db;
    }

    private static void AddAction(SquidDbContext db, int id, string action, string package) =>
        db.AddRange(new DeploymentAction { Id = id, StepId = 4, Name = action },
            new DeploymentActionProperty { ActionId = id, PropertyName = SpecialVariables.Action.PackageId, PropertyValue = package },
            new DeploymentActionProperty { ActionId = id, PropertyName = SpecialVariables.Action.PackageFeedId, PropertyValue = "6" });
}
