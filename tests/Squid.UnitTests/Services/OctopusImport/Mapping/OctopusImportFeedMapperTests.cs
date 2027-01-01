using System.Linq;
using Squid.Core.Services.OctopusImport;
using Squid.Core.Services.OctopusImport.Mapping;
using Squid.Core.Services.OctopusImport.Octopus;
using Squid.Core.Services.OctopusImport.Secrets;
using Squid.UnitTests.Services.OctopusImport.Secrets;
using Squid.Message.Enums.OctopusImport;

namespace Squid.UnitTests.Services.OctopusImport.Mapping;

public class OctopusImportFeedMapperTests
{
    private readonly OctopusImportFeedMapper _mapper = new();

    [Theory]
    [InlineData("Docker", "Docker Registry")]
    [InlineData("NuGet", "NuGet")]
    [InlineData("Helm", "Helm")]
    [InlineData("GitHub Repository", "GitHub")]
    public void MapToCreateCommand_MapsSupportedFeedTypes(string octopusFeedType, string expectedSquidFeedType)
    {
        var feed = Feed(octopusFeedType);

        var result = _mapper.MapToCreateCommand(
            Resource(feed),
            7);

        result.HasBlockers.ShouldBeFalse();
        result.CreateCommand.ShouldNotBeNull();
        result.UpdateCommand.ShouldBeNull();
        result.CreateCommand.FeedType.ShouldBe(expectedSquidFeedType);
        result.CreateCommand.FeedUri.ShouldBe("https://feed.example");
        result.CreateCommand.Name.ShouldBe("Source Feed");
        result.CreateCommand.Slug.ShouldBe("source-feed");
        result.CreateCommand.SpaceId.ShouldBe(7);
        result.CreateCommand.PackageAcquisitionLocationOptions.ShouldBeEmpty();
    }

    [Fact]
    public void MapToCreateCommand_PreservesNonSensitiveFeedProperties()
    {
        var feed = Feed("Docker");
        feed.RegistryPath = "library";
        feed.ApiVersion = "v2";
        feed.DownloadAttempts = 3;
        feed.DownloadRetryBackoffSeconds = 15;

        var result = _mapper.MapToCreateCommand(Resource(feed), 7);

        result.CreateCommand.Properties["RegistryPath"].ShouldBe("library");
        result.CreateCommand.Properties["ApiVersion"].ShouldBe("v2");
        result.CreateCommand.Properties["DownloadAttempts"].ShouldBe("3");
        result.CreateCommand.Properties["DownloadRetryBackoffSeconds"].ShouldBe("15");
    }

    [Fact]
    public void MapToCreateCommand_OmitsCredentialsAndAddsWarning()
    {
        var feed = Feed("NuGet");
        feed.Username = "octopus-user";
        feed.Password = "encrypted-source-secret";

        var result = _mapper.MapToCreateCommand(Resource(feed), 7);

        result.CreateCommand.Username.ShouldBeNull();
        result.CreateCommand.Password.ShouldBeNull();
        result.CreateCommand.Properties[OctopusImportManualConfiguration.RequiredPropertyName].ShouldBe("true");
        result.CreateCommand.Properties[OctopusImportManualConfiguration.FieldsPropertyName].ShouldBe(OctopusImportManualConfiguration.FeedCredentialsField);
        result.ManualConfigurationMarkers.Single().ReasonCode.ShouldBe(OctopusImportRedactionDiagnosticCodes.FeedCredentialsOmitted);
        result.Diagnostics.Select(d => d.Code).ShouldContain(OctopusImportFeedMappingDiagnosticCodes.CredentialsOmitted);
        result.Diagnostics.All(d => d.Message.Contains("encrypted-source-secret", StringComparison.OrdinalIgnoreCase)).ShouldBeFalse();
    }

    [Fact]
    public void MapToUpdateCommand_OmitsCredentialsAndTargetsDestinationFeed()
    {
        var feed = Feed("Helm");
        feed.Username = "helm-user";
        feed.Password = "helm-password";

        var result = _mapper.MapToUpdateCommand(Resource(feed), 42, 7);

        result.CreateCommand.ShouldBeNull();
        result.UpdateCommand.ShouldNotBeNull();
        result.UpdateCommand.Id.ShouldBe(42);
        result.UpdateCommand.FeedType.ShouldBe("Helm");
        result.UpdateCommand.Username.ShouldBeNull();
        result.UpdateCommand.PasswordNewValue.ShouldBeNull();
        result.UpdateCommand.SpaceId.ShouldBe(7);
        result.Diagnostics.Select(d => d.Code).ShouldContain(OctopusImportFeedMappingDiagnosticCodes.CredentialsOmitted);
    }

    [Fact]
    public void MapToCreateCommand_MapsGitHubCompatibleFeedByUri()
    {
        var feed = Feed("External");
        feed.FeedUri = "https://api.github.com/repos/octopus/example/releases";

        var result = _mapper.MapToCreateCommand(Resource(feed), 7);

        result.HasBlockers.ShouldBeFalse();
        result.CreateCommand.FeedType.ShouldBe("GitHub");
    }

    [Fact]
    public void MapToCreateCommand_WhenFeedTypeIsUnsupported_AddsBlocker()
    {
        var feed = Feed("Maven");

        var result = _mapper.MapToCreateCommand(Resource(feed), 7);

        result.HasBlockers.ShouldBeTrue();
        result.Diagnostics.Single().Severity.ShouldBe(OctopusImportCompatibilitySeverity.Blocker);
        result.Diagnostics.Single().Code.ShouldBe(OctopusImportFeedMappingDiagnosticCodes.UnsupportedFeedType);
        result.CreateCommand.FeedType.ShouldBe("Maven");
    }

    [Fact]
    public void MapToCreateCommand_WhenResourceIsNotFeed_Throws()
    {
        Should.Throw<ArgumentException>(() => _mapper.MapToCreateCommand(
            new OctopusResourceNode(
                "Projects-1",
                "Project",
                OctopusResourceKind.Project,
                OctopusDocumentKind.Project,
                "Projects-1.json",
                "Projects-1",
                null,
                false,
                new OctopusProjectDto()),
            7));
    }

    [Fact]
    public void MapToCreateCommand_WithExportSecrets_ImportsDecryptedCredentialsWithoutManualMarker()
    {
        var mapper = new OctopusImportFeedMapper(new OctopusExportSecretsAccessor { Secrets = OctopusExportSecrets.FromPassword("export-pw") });
        var feed = Feed("Docker");
        feed.Username = "robot";
        feed.Password = OctopusExportTestCipher.Encrypt("registry-token", "export-pw");

        var result = mapper.MapToCreateCommand(Resource(feed), 7);

        result.CreateCommand.Username.ShouldBe("robot");
        result.CreateCommand.Password.ShouldBe("registry-token");
        result.ManualConfigurationMarkers.ShouldBeEmpty();
        result.CreateCommand.Properties.ShouldNotContainKey(OctopusImportManualConfiguration.RequiredPropertyName);
        result.Diagnostics.Select(d => d.Code).ShouldNotContain(OctopusImportFeedMappingDiagnosticCodes.CredentialsOmitted);
        result.Diagnostics.ShouldAllBe(d => !d.Message.Contains("registry-token"));
    }

    [Fact]
    public void MapToUpdateCommand_WithExportSecrets_SetsPasswordNewValue()
    {
        var mapper = new OctopusImportFeedMapper(new OctopusExportSecretsAccessor { Secrets = OctopusExportSecrets.FromPassword("export-pw") });
        var feed = Feed("Helm");
        feed.Username = "helm-user";
        feed.Password = OctopusExportTestCipher.Encrypt("helm-secret", "export-pw");

        var result = mapper.MapToUpdateCommand(Resource(feed), 42, 7);

        result.UpdateCommand.Username.ShouldBe("helm-user");
        result.UpdateCommand.PasswordNewValue.ShouldBe("helm-secret");
    }

    [Fact]
    public void MapToCreateCommand_UsernameWithoutPassword_ImportsUsernameEvenWithoutSecrets()
    {
        var feed = Feed("NuGet");
        feed.Username = "anonymous-reader";

        var result = _mapper.MapToCreateCommand(Resource(feed), 7);

        result.CreateCommand.Username.ShouldBe("anonymous-reader");
        result.CreateCommand.Password.ShouldBeNull();
        result.ManualConfigurationMarkers.ShouldBeEmpty();
    }

    [Fact]
    public void MapToCreateCommand_PasswordEncryptedWithAnotherPassword_DropsBothAndKeepsMarker()
    {
        var mapper = new OctopusImportFeedMapper(new OctopusExportSecretsAccessor { Secrets = OctopusExportSecrets.FromPassword("export-pw") });
        var feed = Feed("Docker");
        feed.Username = "robot";
        feed.Password = OctopusExportTestCipher.Encrypt("registry-token", "different");

        var result = mapper.MapToCreateCommand(Resource(feed), 7);

        result.CreateCommand.Username.ShouldBeNull();
        result.CreateCommand.Password.ShouldBeNull();
        result.ManualConfigurationMarkers.Single().ReasonCode.ShouldBe(OctopusImportRedactionDiagnosticCodes.FeedCredentialsOmitted);
    }

    [Theory]
    [InlineData("feeds-builtin")]
    [InlineData("feeds-builtin-0123456789ABCDEF0123456789ABCDEF")]
    [InlineData("feeds-builtin-releases")]
    public void MapToCreateCommand_ReservedBuiltInFeedIdWithExternalType_BlocksCreation(string reservedId)
    {
        var feed = Feed("NuGet");
        feed.Id = reservedId;

        var result = _mapper.MapToCreateCommand(Resource(feed), 7);

        result.Diagnostics.ShouldContain(d =>
            d.Severity == OctopusImportCompatibilitySeverity.Blocker
            && d.Code == OctopusImportFeedMappingDiagnosticCodes.UnsupportedFeedType);
    }

    [Fact]
    public void PackageMapperSupport_TryResolveFeedId_MatchesExportSuffixWithoutConfusingProjectReleaseFeed()
    {
        const string suffixedBuiltIn = "feeds-builtin-0123456789ABCDEF0123456789ABCDEF";
        var builtInMap = new OctopusImportIdMap();
        builtInMap.AddReused(Resource(new OctopusFeedDto { Id = suffixedBuiltIn, Name = "Octopus Server (built-in)", FeedType = "BuiltIn" }), 99);

        Squid.Core.Services.OctopusImport.Mapping.Actions.OctopusImportPackageMapperSupport
            .TryResolveFeedId("feeds-builtin", builtInMap, out var resolved)
            .ShouldBeTrue();
        resolved.ShouldBe(99);

        var projectReleaseMap = new OctopusImportIdMap();
        projectReleaseMap.AddReused(Resource(new OctopusFeedDto { Id = "feeds-builtin-releases", Name = "Octopus Releases", FeedType = "OctopusProject" }), 88);

        Squid.Core.Services.OctopusImport.Mapping.Actions.OctopusImportPackageMapperSupport
            .TryResolveFeedId("feeds-builtin", projectReleaseMap, out _)
            .ShouldBeFalse();

        var ambiguousMap = new OctopusImportIdMap();
        ambiguousMap.AddReused(Resource(new OctopusFeedDto { Id = "Feeds-1-0123456789ABCDEF0123456789ABCDEF", Name = "Feed A", FeedType = "NuGet" }), 101);
        ambiguousMap.AddReused(Resource(new OctopusFeedDto { Id = "Feeds-1-FEDCBA9876543210FEDCBA9876543210", Name = "Feed B", FeedType = "NuGet" }), 102);

        Squid.Core.Services.OctopusImport.Mapping.Actions.OctopusImportPackageMapperSupport
            .TryResolveFeedId("Feeds-1", ambiguousMap, out _)
            .ShouldBeFalse();
    }

    [Theory]
    [InlineData("feeds-builtin")]
    [InlineData("feeds-builtin-0123456789ABCDEF0123456789ABCDEF")]
    public void HelmChartUpgradeMapper_BuiltInFeed_BlocksMapping(string feedId)
    {
        var idMap = new OctopusImportIdMap();
        idMap.AddReused(Resource(new OctopusFeedDto { Id = feedId, Name = "Octopus Server (built-in)", FeedType = "BuiltIn" }), 99);
        var mapper = new Squid.Core.Services.OctopusImport.Mapping.Actions.OctopusHelmChartUpgradeActionMapper();
        var action = new OctopusDeploymentActionDto
        {
            Id = "Actions-1",
            Name = "Upgrade chart",
            ActionType = "Octopus.HelmChartUpgrade",
            Packages = [new OctopusActionPackageDto { Name = "", PackageId = "my-chart", FeedId = feedId }]
        };

        var result = mapper.Map(action, new Squid.Core.Services.OctopusImport.Mapping.Actions.OctopusImportActionMappingContext(idMap, 7));

        result.Diagnostics.ShouldContain(d =>
            d.Severity == OctopusImportCompatibilitySeverity.Blocker
            && d.Code == Squid.Core.Services.OctopusImport.Mapping.Actions.OctopusImportActionMappingDiagnosticCodes.HelmBuiltInFeedUnsupported
            && d.Message == OctopusBuiltInFeeds.HelmBuiltInFeedMessage);
    }

    [Fact]
    public void KubernetesActionMapperSupport_TryResolveFeedId_MatchesBothDirectionsWithoutAmbiguityOrBuiltInPrefixCollision()
    {
        const string suffixedBuiltIn = "feeds-builtin-0123456789ABCDEF0123456789ABCDEF";
        var bareMap = new OctopusImportIdMap();
        bareMap.AddReused(Resource(new OctopusFeedDto { Id = "feeds-builtin", Name = "Octopus Server (built-in)", FeedType = "BuiltIn" }), 99);

        Squid.Core.Services.OctopusImport.Mapping.Actions.OctopusImportKubernetesActionMapperSupport
            .TryResolveFeedId(suffixedBuiltIn, bareMap, out var resolvedBare)
            .ShouldBeTrue();
        resolvedBare.ShouldBe(99);

        Squid.Core.Services.OctopusImport.Mapping.Actions.OctopusImportKubernetesActionMapperSupport
            .TryResolveFeedId("feeds", bareMap, out _)
            .ShouldBeFalse();

        var projectReleaseMap = new OctopusImportIdMap();
        projectReleaseMap.AddReused(Resource(new OctopusFeedDto { Id = "feeds-builtin-releases", Name = "Octopus Releases", FeedType = "OctopusProject" }), 88);

        Squid.Core.Services.OctopusImport.Mapping.Actions.OctopusImportKubernetesActionMapperSupport
            .TryResolveFeedId("feeds-builtin", projectReleaseMap, out _)
            .ShouldBeFalse();

        var ambiguousMap = new OctopusImportIdMap();
        ambiguousMap.AddReused(Resource(new OctopusFeedDto { Id = "Feeds-1-0123456789ABCDEF0123456789ABCDEF", Name = "Feed A", FeedType = "Docker" }), 101);
        ambiguousMap.AddReused(Resource(new OctopusFeedDto { Id = "Feeds-1-FEDCBA9876543210FEDCBA9876543210", Name = "Feed B", FeedType = "Docker" }), 102);

        Squid.Core.Services.OctopusImport.Mapping.Actions.OctopusImportKubernetesActionMapperSupport
            .TryResolveFeedId("Feeds-1", ambiguousMap, out _)
            .ShouldBeFalse();

        var ambiguousShortPrefixMap = new OctopusImportIdMap();
        ambiguousShortPrefixMap.AddReused(Resource(new OctopusFeedDto { Id = "Feeds-3-AAAA", Name = "Feed A", FeedType = "Docker" }), 201);
        ambiguousShortPrefixMap.AddReused(Resource(new OctopusFeedDto { Id = "Feeds-3-BBBB", Name = "Feed B", FeedType = "Docker" }), 202);

        Squid.Core.Services.OctopusImport.Mapping.Actions.OctopusImportKubernetesActionMapperSupport
            .TryResolveFeedId("Feeds-3", ambiguousShortPrefixMap, out _)
            .ShouldBeFalse();
    }

    [Theory]
    [InlineData("feeds-builtin")]
    [InlineData("feeds-builtin-0123456789ABCDEF0123456789ABCDEF")]
    public void KubernetesDeployContainersMapper_BuiltInFeed_BlocksMapping(string feedId)
    {
        var idMap = new OctopusImportIdMap();
        idMap.AddReused(Resource(new OctopusFeedDto { Id = feedId, Name = "Octopus Server (built-in)", FeedType = "BuiltIn" }), 99);
        var mapper = new Squid.Core.Services.OctopusImport.Mapping.Actions.OctopusKubernetesDeployContainersActionMapper();
        var action = new OctopusDeploymentActionDto
        {
            Id = "Actions-1",
            Name = "Deploy web",
            ActionType = "Octopus.KubernetesDeployContainers",
            Packages = [new OctopusActionPackageDto { Name = "web", PackageId = "my-org/web", FeedId = feedId }],
            Properties = new Dictionary<string, string>
            {
                ["Octopus.Action.KubernetesContainers.Containers"] = $"[{{\"Name\":\"web\",\"PackageId\":\"my-org/web\",\"FeedId\":\"{feedId}\"}}]"
            }
        };

        var result = mapper.Map(action, new Squid.Core.Services.OctopusImport.Mapping.Actions.OctopusImportActionMappingContext(idMap, 7));

        result.Diagnostics.ShouldContain(d =>
            d.Severity == OctopusImportCompatibilitySeverity.Blocker
            && d.Code == Squid.Core.Services.OctopusImport.Mapping.Actions.OctopusImportActionMappingDiagnosticCodes.ContainerBuiltInFeedUnsupported
            && d.Message == OctopusBuiltInFeeds.ContainerBuiltInFeedMessage);
    }

    private static OctopusFeedDto Feed(string feedType)
        => new()
        {
            Id = "Feeds-1",
            Name = "Source Feed",
            Slug = "source-feed",
            FeedType = feedType,
            FeedUri = "https://feed.example"
        };

    private static OctopusResourceNode Resource(OctopusFeedDto feed)
        => new(
            feed.Id,
            feed.Name,
            OctopusResourceKind.Feed,
            OctopusDocumentKind.Feed,
            $"{feed.Id}.json",
            null,
            null,
            false,
            feed);
}
