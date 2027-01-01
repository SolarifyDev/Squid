using System.Linq;
using Squid.Core.Services.OctopusImport;
using Squid.Core.Services.OctopusImport.Mapping;
using Squid.Core.Services.OctopusImport.Octopus;
using Squid.Message.Enums.OctopusImport;
using Squid.Message.Models.OctopusImport;
using static Squid.UnitTests.Services.OctopusImport.OctopusImportScenario;

namespace Squid.UnitTests.Services.OctopusImport;

/// <summary>
/// Whole-space scope (D4) through the real extraction → graph → dependency planner → preview planner → validator
/// chain. A resource no imported project uses that Squid cannot write is skipped with a reason and one grouped Warning
/// per kind; the same resource used by a project blocks in the preview. Unused name conflicts skip, never rename.
/// </summary>
public class OctopusImportWholeSpaceScopeTests
{
    private const string ProjectId = "Projects-1";

    public enum UnwritableCase
    {
        MavenFeed,
        AzureSubscriptionAccount,
        LibraryWithTenantTagScope,
        LibraryWithAccountVariable,
        LibraryWithMachineScope
    }

    [Theory]
    [InlineData(UnwritableCase.MavenFeed, "Feeds-9", "Feed")]
    [InlineData(UnwritableCase.AzureSubscriptionAccount, "Accounts-9", "Account")]
    [InlineData(UnwritableCase.LibraryWithTenantTagScope, "LibraryVariableSets-9", "LibraryVariableSet")]
    [InlineData(UnwritableCase.LibraryWithAccountVariable, "LibraryVariableSets-9", "LibraryVariableSet")]
    [InlineData(UnwritableCase.LibraryWithMachineScope, "LibraryVariableSets-9", "LibraryVariableSet")]
    public async Task UnusedResourceSquidCannotWrite_SkippedWithReason_GroupedWarning_ImportNotBlocked(UnwritableCase unwritable, string sourceId, string kind)
    {
        var plan = await Unwritable(unwritable, used: false).PlanAsync();

        var resource = plan.Resource(sourceId);
        resource.PreviewAction.ShouldBe(OctopusImportPreviewAction.Skip, Describe(plan));
        resource.OutcomeState.ShouldBe(OctopusImportResourceOutcomeState.Skipped);
        resource.Diagnostics.ShouldContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.UnreferencedResourceSkipped && d.Severity == OctopusImportCompatibilitySeverity.Info);
        var grouped = plan.Preview.Diagnostics.Single(d => d.Code == OctopusImportPreviewDiagnosticCodes.UnreferencedResourcesSkipped);
        (grouped.Severity, grouped.ResourceType).ShouldBe((OctopusImportCompatibilitySeverity.Warning, kind));
        grouped.Message.ShouldStartWith($"1 Octopus {kind} resource(s)");
        grouped.Message.ShouldContain("Unused");
        plan.BlocksConfirmation.ShouldBeFalse(Describe(plan));
        plan.Resource(ProjectId).PreviewAction.ShouldBe(OctopusImportPreviewAction.Create);
    }

    // What an unused library owns is skipped with it, and none of its variables asks for input or blocks on a scope.
    [Theory]
    [InlineData(UnwritableCase.LibraryWithTenantTagScope)]
    [InlineData(UnwritableCase.LibraryWithAccountVariable)]
    [InlineData(UnwritableCase.LibraryWithMachineScope)]
    public async Task UnusedLibrarySkipped_ItsVariableSetAndVariablesSkippedWithIt(UnwritableCase unwritable)
    {
        var plan = await Unwritable(unwritable, used: false).PlanAsync();

        var owned = plan.Preview.Resources.Where(r => r.SourceId.StartsWith(LibraryVariableSetId("LibraryVariableSets-9")) || r.SourceId.StartsWith("LibraryVariableSets-9/variable/")).ToList();
        owned.Count.ShouldBe(2, Describe(plan));
        owned.ShouldAllBe(r => r.PreviewAction == OctopusImportPreviewAction.Skip && r.Diagnostics.Single().Code == OctopusImportPreviewDiagnosticCodes.SkippedWithOwner);
        plan.Validation.RequiredInputs.ShouldBeEmpty();
        plan.Validation.Diagnostics.ShouldNotContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.UnmappableVariableScope);
    }

    // The same resource used by an imported project blocks in the preview — before confirmation, with the mapper's rule.
    [Theory]
    [InlineData(UnwritableCase.MavenFeed, "Feeds-9", OctopusImportFeedMappingDiagnosticCodes.UnsupportedFeedType)]
    [InlineData(UnwritableCase.LibraryWithTenantTagScope, "LibraryVariableSets-9/variable/lib-var-1", OctopusImportPreviewDiagnosticCodes.UnmappableVariableScope)]
    [InlineData(UnwritableCase.LibraryWithAccountVariable, "LibraryVariableSets-9/variable/lib-var-1", OctopusImportVariableMappingDiagnosticCodes.UnsupportedVariableType)]
    [InlineData(UnwritableCase.LibraryWithMachineScope, "LibraryVariableSets-9/variable/lib-var-1", OctopusImportPreviewDiagnosticCodes.UnmappableVariableScope)]
    public async Task UsedResourceSquidCannotWrite_BlocksInThePreview(UnwritableCase unwritable, string blockedSourceId, string code)
    {
        var plan = await Unwritable(unwritable, used: true).PlanAsync();

        plan.BlocksConfirmation.ShouldBeTrue(Describe(plan));
        plan.Blockers.ShouldContain(d => d.Code == code && d.SourceId == blockedSourceId, Describe(plan));
        plan.Preview.Resources.ShouldNotContain(r => r.Diagnostics.Any(d => d.Code == OctopusImportPreviewDiagnosticCodes.UnreferencedResourceSkipped));
        plan.Preview.Diagnostics.ShouldNotContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.UnreferencedResourcesSkipped);
    }

    [Fact]
    public async Task UsedUnsupportedFeed_ResourceItselfBlocked()
    {
        var plan = await Unwritable(UnwritableCase.MavenFeed, used: true).PlanAsync();

        var feed = plan.Resource("Feeds-9");
        (feed.PreviewAction, feed.OutcomeState).ShouldBe((OctopusImportPreviewAction.Blocked, OctopusImportResourceOutcomeState.Blocked));
        feed.Diagnostics.Single(d => d.Severity == OctopusImportCompatibilitySeverity.Blocker).Message.ShouldContain("'Maven'");
    }

    // Squid imports everything it can: an unused resource Squid can write is still created.
    [Fact]
    public async Task UnusedResourcesSquidCanWrite_StillCreated()
    {
        var plan = await Space().Feed("Feeds-8", "Spare registry", "Docker").Account("Accounts-8", "Spare token", "Token").Library("LibraryVariableSets-8", "Spare library", Var("spare-var", "Spare", "1")).PlanAsync();

        new[] { "Feeds-8", "Accounts-8", "LibraryVariableSets-8", VariableId("LibraryVariableSets-8", "spare-var") }.Select(id => plan.Resource(id).PreviewAction).ShouldAllBe(a => a == OctopusImportPreviewAction.Create);
        plan.Preview.Diagnostics.ShouldNotContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.UnreferencedResourcesSkipped);
        plan.BlocksConfirmation.ShouldBeFalse(Describe(plan));
    }

    // ── Built-in package repository ────────────────────────────────────────

    [Theory]
    [InlineData("BuiltIn", "feeds-builtin")]
    [InlineData("OctopusProject", "feeds-builtin-releases")]
    public async Task UnusedBuiltInFeed_ExcludedWithInfo_NotAWarning(string feedType, string feedId)
    {
        var plan = await Space().Feed(feedId, "Octopus Server (built-in)", feedType).PlanAsync();

        var feed = plan.Resource(feedId);
        feed.PreviewAction.ShouldBe(OctopusImportPreviewAction.Skip);
        feed.Diagnostics.Single().Code.ShouldBe(OctopusImportPreviewDiagnosticCodes.BuiltInFeedExcluded);
        feed.Diagnostics.Single().Severity.ShouldBe(OctopusImportCompatibilitySeverity.Info);
        plan.Preview.Diagnostics.ShouldNotContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.UnreferencedResourcesSkipped);
        plan.BlocksConfirmation.ShouldBeFalse(Describe(plan));
    }

    // A same-named external Squid feed must not stand in for Octopus's built-in repository.
    [Fact]
    public async Task UsedBuiltInFeed_InTheSource_BlockedWhenOnlyANamesakeExternalFeedExists()
    {
        var plan = await Space(PackageScriptAction("deploy-package", "feeds-builtin")).Feed("feeds-builtin", "Octopus Server (built-in)", "BuiltIn").Existing(OctopusResourceKind.Feed, 5, "Octopus Server (built-in)").PlanAsync();

        var feed = plan.Resource("feeds-builtin");
        feed.PreviewAction.ShouldBe(OctopusImportPreviewAction.Blocked);
        feed.Diagnostics.Single().Code.ShouldBe(OctopusImportPreviewDiagnosticCodes.BuiltInFeedEquivalentMissing);
        plan.BlocksConfirmation.ShouldBeTrue();
    }

    [Fact]
    public async Task UsedBuiltInFeed_ReusesSpaceBuiltInFeed_AndWarnsPackagesAreNotMigrated()
    {
        var plan = await Space(PackageScriptAction("deploy-package", "feeds-builtin"))
            .Feed("feeds-builtin", "Octopus Server (built-in)", "BuiltIn")
            .Existing(OctopusResourceKind.Feed, 5, "Octopus Server (built-in)")
            .ExistingBuiltInFeed(99)
            .PlanAsync();

        var feed = plan.Resource("feeds-builtin");
        feed.PreviewAction.ShouldBe(OctopusImportPreviewAction.ReuseExisting);
        feed.DestinationId.ShouldBe(99);
        feed.Diagnostics.ShouldContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.BuiltInFeedPackagesNotMigrated && d.Severity == OctopusImportCompatibilitySeverity.Warning);
        plan.BlocksConfirmation.ShouldBeFalse(Describe(plan));
    }

    [Fact]
    public async Task UsedBuiltInProjectReleaseFeed_BlockedEvenWhenSquidBuiltInFeedExists()
    {
        var plan = await Space(PackageScriptAction("deploy-package", "feeds-builtin-releases"))
            .Feed("feeds-builtin-releases", "Octopus Releases", "OctopusProject")
            .ExistingBuiltInFeed(99)
            .PlanAsync();

        var feed = plan.Resource("feeds-builtin-releases");
        feed.PreviewAction.ShouldBe(OctopusImportPreviewAction.Blocked);
        feed.Diagnostics.Single().Code.ShouldBe(OctopusImportPreviewDiagnosticCodes.BuiltInFeedReferenced);
        plan.BlocksConfirmation.ShouldBeTrue();
    }

    // A built-in package repository omitted from the source (e.g., REST) is synthesized and mapped when Squid's built-in feed exists,
    // or blocked with BuiltInFeedEquivalentMissing when it is missing.
    [Theory]
    [InlineData("feeds-builtin")]
    [InlineData("feeds-builtin-0123456789ABCDEF0123456789ABCDEF")]
    public async Task UsedBuiltInFeed_AbsentFromTheSource_SynthesizedAndMappedOrBlocked(string feedId)
    {
        var missing = await Space(PackageScriptAction("deploy-package", feedId)).PlanAsync();

        var missingFeed = missing.Resource(feedId);
        missingFeed.PreviewAction.ShouldBe(OctopusImportPreviewAction.Blocked);
        missingFeed.Diagnostics.Single().Code.ShouldBe(OctopusImportPreviewDiagnosticCodes.BuiltInFeedEquivalentMissing);
        missingFeed.Diagnostics.Single().Message.ShouldBe(OctopusBuiltInFeeds.EquivalentMissingMessage);
        missing.Validation.Diagnostics.ShouldNotContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.UnresolvedReference);

        var present = await Space(PackageScriptAction("deploy-package", feedId)).ExistingBuiltInFeed(99).PlanAsync();

        var mappedFeed = present.Resource(feedId);
        mappedFeed.PreviewAction.ShouldBe(OctopusImportPreviewAction.ReuseExisting);
        mappedFeed.DestinationId.ShouldBe(99);
        mappedFeed.Diagnostics.ShouldContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.BuiltInFeedPackagesNotMigrated && d.Severity == OctopusImportCompatibilitySeverity.Warning);
        present.BlocksConfirmation.ShouldBeFalse(Describe(present));
    }

    // The project-release feed is omitted from the API source and has no Squid equivalent, so the step that uses it is refused by name.
    [Fact]
    public async Task UsedProjectReleaseFeed_AbsentFromTheSource_NamedNotUnresolved()
    {
        var plan = await Space(PackageScriptAction("deploy-package", "feeds-builtin-releases")).PlanAsync();

        plan.Validation.Diagnostics.ShouldContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.BuiltInFeedReferenced && d.Message == OctopusBuiltInFeeds.ReferencedMessage);
        plan.Validation.Diagnostics.ShouldNotContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.UnresolvedReference);
    }

    [Fact]
    public async Task ReleasePullingFromTheBuiltInFeed_ReusesSpaceBuiltInFeed_WhenPresent()
    {
        var plan = await Space()
            .Channel("Channels-1", ProjectId, "Default")
            .ReleaseWithPackage("Releases-1", ProjectId, "Channels-1", "1.0.0", "deploy", "feeds-builtin")
            .ExistingBuiltInFeed(99)
            .PlanAsync();

        var feed = plan.Resource("feeds-builtin");
        feed.PreviewAction.ShouldBe(OctopusImportPreviewAction.ReuseExisting);
        feed.DestinationId.ShouldBe(99);
        plan.Validation.Diagnostics.ShouldNotContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.BuiltInFeedReferenced || d.Code == OctopusImportPreviewDiagnosticCodes.BuiltInFeedEquivalentMissing);
        plan.BlocksConfirmation.ShouldBeFalse(Describe(plan));
    }

    [Fact]
    public async Task ReleasePullingFromTheProjectReleaseFeed_NamedNotUnmapped()
    {
        var plan = await Space().Channel("Channels-1", ProjectId, "Default").ReleaseWithPackage("Releases-1", ProjectId, "Channels-1", "1.0.0", "deploy", "feeds-builtin-releases").PlanAsync();

        plan.Validation.Diagnostics.ShouldContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.BuiltInFeedReferenced && d.SourceId == "Releases-1");
        plan.Validation.Diagnostics.ShouldNotContain(d => d.Code == OctopusImportConfirmationDiagnosticCodes.MissingReleasePackageFeedMapping);
    }

    [Fact]
    public async Task BuiltInFeedIdWithOctopusProjectType_BlocksRootFeedWithoutDuplicatingOnReleases()
    {
        var plan = await Space()
            .Feed("feeds-builtin", "Mismatched", "OctopusProject")
            .Channel("Channels-1", ProjectId, "Default")
            .ReleaseWithPackage("Releases-1", ProjectId, "Channels-1", "1.0.0", "deploy", "feeds-builtin")
            .PlanAsync();

        plan.Resource("feeds-builtin").PreviewAction.ShouldBe(OctopusImportPreviewAction.Blocked);
        plan.Resource("feeds-builtin").Diagnostics.Single().Code.ShouldBe(OctopusImportPreviewDiagnosticCodes.BuiltInFeedReferenced);
        plan.Validation.Diagnostics.ShouldNotContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.BuiltInFeedEquivalentMissing);
        plan.Validation.Diagnostics.ShouldNotContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.BuiltInFeedReferenced && d.SourceId == "Releases-1");
    }

    [Fact]
    public async Task BuiltInFeedIdWithNuGetType_BlockedNeverCreatesExternalFeed()
    {
        var plan = await Space(PackageScriptAction("deploy-package", "feeds-builtin"))
            .Feed("feeds-builtin", "Tampered", "NuGet")
            .PlanAsync();

        var feed = plan.Resource("feeds-builtin");
        feed.PreviewAction.ShouldBe(OctopusImportPreviewAction.Blocked);
        feed.Diagnostics.Single().Code.ShouldBe(OctopusImportPreviewDiagnosticCodes.BuiltInFeedReferenced);
        feed.Diagnostics.Single().Message.ShouldContain(OctopusBuiltInFeeds.NonStandardBuiltInMessage);
        plan.BlocksConfirmation.ShouldBeTrue();
    }

    [Fact]
    public async Task MissingSquidBuiltInFeed_DoesNotDuplicateBlockerOnEveryRelease()
    {
        var plan = await Space()
            .Channel("Channels-1", ProjectId, "Default")
            .ReleaseWithPackage("Releases-1", ProjectId, "Channels-1", "1.0.0", "deploy", "feeds-builtin")
            .PlanAsync();

        plan.Resource("feeds-builtin").PreviewAction.ShouldBe(OctopusImportPreviewAction.Blocked);
        plan.Resource("feeds-builtin").Diagnostics.Single().Code.ShouldBe(OctopusImportPreviewDiagnosticCodes.BuiltInFeedEquivalentMissing);
        plan.Validation.Diagnostics.ShouldNotContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.BuiltInFeedEquivalentMissing && d.SourceId == "Releases-1");
        plan.BlocksConfirmation.ShouldBeTrue();
    }

    [Fact]
    public async Task SuffixedBuiltInFeedIdWithOctopusProjectType_PrefixMatchedWithoutEquivalentMissing()
    {
        const string suffixedId = "feeds-builtin-0123456789ABCDEF0123456789ABCDEF";
        var plan = await Space(PackageScriptAction("deploy-package", suffixedId))
            .Feed(suffixedId, "Mismatched", "OctopusProject")
            .Channel("Channels-1", ProjectId, "Default")
            .ReleaseWithPackage("Releases-1", ProjectId, "Channels-1", "1.0.0", "deploy", "feeds-builtin")
            .PlanAsync();

        plan.Preview.Resources.Count(r => r.SourceType == "Feed").ShouldBe(1);
        plan.Resource(suffixedId).PreviewAction.ShouldBe(OctopusImportPreviewAction.Blocked);
        plan.Resource(suffixedId).Diagnostics.Single().Code.ShouldBe(OctopusImportPreviewDiagnosticCodes.BuiltInFeedReferenced);
        plan.Validation.Diagnostics.ShouldNotContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.BuiltInFeedEquivalentMissing);
        plan.Validation.Diagnostics.ShouldNotContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.BuiltInFeedReferenced && d.SourceId == "Releases-1");
    }

    [Fact]
    public async Task RepeatImport_StillWarnsBuiltInFeedPackagesNotMigrated()
    {
        var plan = await Space(PackageScriptAction("deploy-package", "feeds-builtin"))
            .Feed("feeds-builtin", "Octopus Server (built-in)", "BuiltIn")
            .ExistingBuiltInFeed(99)
            .ExistingMapping(OctopusResourceKind.Feed, "feeds-builtin", 99)
            .PlanAsync();

        var feed = plan.Resource("feeds-builtin");
        feed.PreviewAction.ShouldBe(OctopusImportPreviewAction.AlreadyImported);
        feed.Diagnostics.ShouldContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.BuiltInFeedPackagesNotMigrated && d.Severity == OctopusImportCompatibilitySeverity.Warning);
        plan.BlocksConfirmation.ShouldBeFalse(Describe(plan));
    }

    [Fact]
    public async Task NonStandardIdWithBuiltInType_ReportsNonStandardBuiltInMessage()
    {
        var plan = await Space(PackageScriptAction("deploy-package", "Feeds-99"))
            .Feed("Feeds-99", "Custom built-in", "BuiltIn")
            .ExistingBuiltInFeed(99)
            .PlanAsync();

        var feed = plan.Resource("Feeds-99");
        feed.PreviewAction.ShouldBe(OctopusImportPreviewAction.Blocked);
        feed.Diagnostics.Single().Code.ShouldBe(OctopusImportPreviewDiagnosticCodes.BuiltInFeedReferenced);
        feed.Diagnostics.Single().Message.ShouldContain(OctopusBuiltInFeeds.NonStandardBuiltInMessage);
    }

    [Fact]
    public async Task RepeatImport_UnreferencedBuiltInFeed_DoesNotWarnPackagesNotMigrated()
    {
        var plan = await Space()
            .Feed("feeds-builtin", "Octopus Server (built-in)", "BuiltIn")
            .ExistingBuiltInFeed(99)
            .ExistingMapping(OctopusResourceKind.Feed, "feeds-builtin", 99)
            .PlanAsync();

        var feed = plan.Resource("feeds-builtin");
        feed.PreviewAction.ShouldBe(OctopusImportPreviewAction.AlreadyImported);
        feed.Diagnostics.ShouldNotContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.BuiltInFeedPackagesNotMigrated);
        plan.BlocksConfirmation.ShouldBeFalse(Describe(plan));
    }

    [Fact]
    public async Task SingleBareReferenceToSuffixedBuiltInFeed_ReusesWithoutMissingFeedBlocker()
    {
        const string suffixedId = "feeds-builtin-0123456789ABCDEF0123456789ABCDEF";
        var plan = await Space(PackageScriptAction("deploy-bare", "feeds-builtin"))
            .Feed(suffixedId, "Octopus Server (built-in)", "BuiltIn")
            .ExistingBuiltInFeed(99)
            .PlanAsync();

        plan.Resource(suffixedId).PreviewAction.ShouldBe(OctopusImportPreviewAction.ReuseExisting);
        plan.Resource(suffixedId).DestinationId.ShouldBe(99);
        plan.Validation.Diagnostics.ShouldNotContain(d =>
            d.Code == OctopusImportPreviewDiagnosticCodes.BuiltInFeedEquivalentMissing
            || d.Code == OctopusImportPreviewDiagnosticCodes.UnresolvedReference);
        plan.BlocksConfirmation.ShouldBeFalse(Describe(plan));
    }

    [Fact]
    public async Task SingleSuffixedReferenceToBareBuiltInFeed_ReusesWithoutMissingFeedBlocker()
    {
        const string suffixedId = "feeds-builtin-0123456789ABCDEF0123456789ABCDEF";
        var plan = await Space(PackageScriptAction("deploy-suffixed", suffixedId))
            .Feed("feeds-builtin", "Octopus Server (built-in)", "BuiltIn")
            .ExistingBuiltInFeed(99)
            .PlanAsync();

        plan.Resource("feeds-builtin").PreviewAction.ShouldBe(OctopusImportPreviewAction.ReuseExisting);
        plan.Resource("feeds-builtin").DestinationId.ShouldBe(99);
        plan.Validation.Diagnostics.ShouldNotContain(d =>
            d.Code == OctopusImportPreviewDiagnosticCodes.BuiltInFeedEquivalentMissing
            || d.Code == OctopusImportPreviewDiagnosticCodes.UnresolvedReference);
        plan.BlocksConfirmation.ShouldBeFalse(Describe(plan));
    }

    [Fact]
    public async Task SingleBareReleaseReferenceToSuffixedBuiltInFeed_ReusesWithoutMissingFeedBlocker()
    {
        const string suffixedId = "feeds-builtin-0123456789ABCDEF0123456789ABCDEF";
        var plan = await Space()
            .Feed(suffixedId, "Octopus Server (built-in)", "BuiltIn")
            .Channel("Channels-1", ProjectId, "Default")
            .ReleaseWithPackage("Releases-1", ProjectId, "Channels-1", "1.0.0", "deploy", "feeds-builtin")
            .ExistingBuiltInFeed(99)
            .PlanAsync();

        plan.Resource(suffixedId).PreviewAction.ShouldBe(OctopusImportPreviewAction.ReuseExisting);
        plan.Resource(suffixedId).DestinationId.ShouldBe(99);
        plan.Validation.Diagnostics.ShouldNotContain(d =>
            d.Code == OctopusImportPreviewDiagnosticCodes.BuiltInFeedEquivalentMissing
            || d.Code == OctopusImportPreviewDiagnosticCodes.UnresolvedReference);
        plan.BlocksConfirmation.ShouldBeFalse(Describe(plan));
    }

    [Theory]
    [InlineData("Octopus.Action.Package.FeedId")]
    [InlineData("Octopus.Action.Package.NuGetFeedId")]
    public async Task ManualStepWithLeftoverDeletedFeedProperty_NotBlocked(string propertyName)
    {
        var manualAction = new
        {
            Id = "approve-1",
            Name = "Approve",
            ActionType = "Octopus.Manual",
            Packages = Array.Empty<object>(),
            Properties = new Dictionary<string, string>
            {
                ["Octopus.Action.Manual.Instructions"] = "Please approve",
                [propertyName] = "Feeds-404"
            }
        };

        var plan = await Space(manualAction).PlanAsync();

        plan.Validation.Diagnostics.ShouldNotContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.UnresolvedReference);
        plan.BlocksConfirmation.ShouldBeFalse(Describe(plan));
    }

    [Fact]
    public async Task InlineScriptWithLeftoverNuGetFeedId_NotBlocked()
    {
        var inlineScript = new
        {
            Id = "script-1",
            Name = "Run inline",
            ActionType = "Octopus.Script",
            Packages = Array.Empty<object>(),
            Properties = new Dictionary<string, string>
            {
                ["Octopus.Action.Script.ScriptSource"] = "Inline",
                ["Octopus.Action.Script.Syntax"] = "Bash",
                ["Octopus.Action.Script.ScriptBody"] = "echo hi",
                ["Octopus.Action.Package.NuGetFeedId"] = "Feeds-404"
            }
        };

        var plan = await Space(inlineScript).PlanAsync();

        plan.Validation.Diagnostics.ShouldNotContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.UnresolvedReference);
        plan.BlocksConfirmation.ShouldBeFalse(Describe(plan));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HelmStepUsingBuiltInFeed_BlockedEvenWhenSquidBuiltInFeedExists(bool viaLegacyProperty)
    {
        object helmAction = viaLegacyProperty
            ? new
            {
                Id = "helm-1",
                Name = "Upgrade chart",
                ActionType = "Octopus.HelmChartUpgrade",
                Packages = Array.Empty<object>(),
                Properties = new Dictionary<string, string>
                {
                    ["Octopus.Action.Package.FeedId"] = "feeds-builtin",
                    ["Octopus.Action.Package.PackageId"] = "my-chart"
                }
            }
            : new
            {
                Id = "helm-1",
                Name = "Upgrade chart",
                ActionType = "Octopus.HelmChartUpgrade",
                Packages = new[] { new { Id = "pkg-1", PackageId = "my-chart", FeedId = "feeds-builtin" } },
                Properties = new Dictionary<string, string>()
            };

        var plan = await Space(helmAction, PackageScriptAction("deploy-script", "feeds-builtin"))
            .ExistingBuiltInFeed(99)
            .PlanAsync();

        plan.Resource("feeds-builtin").PreviewAction.ShouldBe(OctopusImportPreviewAction.ReuseExisting);
        plan.Validation.Diagnostics.ShouldContain(d =>
            d.Severity == OctopusImportCompatibilitySeverity.Blocker
            && d.Code == Squid.Core.Services.OctopusImport.Mapping.Actions.OctopusImportActionMappingDiagnosticCodes.HelmBuiltInFeedUnsupported
            && d.Message == OctopusBuiltInFeeds.HelmBuiltInFeedMessage);
        plan.BlocksConfirmation.ShouldBeTrue();
    }

    [Fact]
    public void FindFeedNode_DoesNotMatchProjectReleaseFeedWhenLookingUpBuiltInFeed()
    {
        var builtInReleases = new OctopusResourceNode("feeds-builtin-releases", "Octopus Releases", OctopusResourceKind.Feed, OctopusDocumentKind.Feed, "feeds-builtin-releases.json", null, null, false, new OctopusFeedDto { Id = "feeds-builtin-releases", Name = "Octopus Releases", FeedType = "OctopusProject" });
        var release = new OctopusResourceNode("Releases-1", "1.0.0", OctopusResourceKind.Release, OctopusDocumentKind.Release, "Releases-1.json", ProjectId, null, false, new OctopusReleaseDto
        {
            Id = "Releases-1",
            ProjectId = ProjectId,
            ChannelId = "Channels-1",
            Version = "1.0.0",
            SelectedPackages =
            [
                new OctopusSelectedPackageDto
                {
                    ActionName = "deploy",
                    Version = "1.0.0",
                    ExtensionData = new Dictionary<string, System.Text.Json.JsonElement>
                    {
                        ["FeedId"] = System.Text.Json.JsonSerializer.SerializeToElement("feeds-builtin")
                    }
                }
            ]
        });
        var graph = new OctopusResourceGraph([builtInReleases, release], [], [], []);
        var plan = new OctopusImportDependencyPlan([builtInReleases, release], [], [], []);
        var preview = new OctopusImportPreviewPlanDto
        {
            GeneratedAt = DateTimeOffset.UtcNow,
            Resources =
            [
                new OctopusImportResourceResultDto { SourceId = "feeds-builtin-releases", SourceType = "Feed", SourceName = "Octopus Releases", PreviewAction = OctopusImportPreviewAction.Blocked, OutcomeState = OctopusImportResourceOutcomeState.Blocked, Diagnostics = [new OctopusImportDiagnosticDto { Severity = OctopusImportCompatibilitySeverity.Blocker, Code = OctopusImportPreviewDiagnosticCodes.BuiltInFeedReferenced, Message = OctopusBuiltInFeeds.ReferencedMessage }] },
                new OctopusImportResourceResultDto { SourceId = "Releases-1", SourceType = "Release", SourceName = "1.0.0", PreviewAction = OctopusImportPreviewAction.Create, OutcomeState = OctopusImportResourceOutcomeState.Pending }
            ]
        };

        var validation = new OctopusImportPreviewValidator().Validate(graph, plan, new OctopusImportConflictDiscoveryResult([]), preview);

        validation.Diagnostics.ShouldContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.BuiltInFeedEquivalentMissing && d.SourceId == "Releases-1");
        validation.Diagnostics.ShouldNotContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.BuiltInFeedReferenced && d.SourceId == "Releases-1");
    }

    [Fact]
    public void FindFeedNode_TwoSuffixedFeedsSharingCanonicalId_DoesNotMatchAmbiguously()
    {
        const string suffixedA = "feeds-builtin-0123456789ABCDEF0123456789ABCDEF";
        const string suffixedB = "feeds-builtin-FEDCBA9876543210FEDCBA9876543210";
        var feedA = new OctopusResourceNode(suffixedA, "Mismatched A", OctopusResourceKind.Feed, OctopusDocumentKind.Feed, "a.json", null, null, false, new OctopusFeedDto { Id = suffixedA, Name = "Mismatched A", FeedType = "OctopusProject" });
        var feedB = new OctopusResourceNode(suffixedB, "Mismatched B", OctopusResourceKind.Feed, OctopusDocumentKind.Feed, "b.json", null, null, false, new OctopusFeedDto { Id = suffixedB, Name = "Mismatched B", FeedType = "OctopusProject" });
        var release = new OctopusResourceNode("Releases-1", "1.0.0", OctopusResourceKind.Release, OctopusDocumentKind.Release, "Releases-1.json", ProjectId, null, false, new OctopusReleaseDto
        {
            Id = "Releases-1",
            ProjectId = ProjectId,
            ChannelId = "Channels-1",
            Version = "1.0.0",
            SelectedPackages =
            [
                new OctopusSelectedPackageDto
                {
                    ActionName = "deploy",
                    Version = "1.0.0",
                    ExtensionData = new Dictionary<string, System.Text.Json.JsonElement>
                    {
                        ["FeedId"] = System.Text.Json.JsonSerializer.SerializeToElement("feeds-builtin")
                    }
                }
            ]
        });
        var graph = new OctopusResourceGraph([feedA, feedB, release], [], [], []);
        var plan = new OctopusImportDependencyPlan([feedA, feedB, release], [], [], []);
        var preview = new OctopusImportPreviewPlanDto
        {
            GeneratedAt = DateTimeOffset.UtcNow,
            Resources =
            [
                new OctopusImportResourceResultDto { SourceId = suffixedA, SourceType = "Feed", SourceName = "Mismatched A", PreviewAction = OctopusImportPreviewAction.Blocked, OutcomeState = OctopusImportResourceOutcomeState.Blocked, Diagnostics = [new OctopusImportDiagnosticDto { Severity = OctopusImportCompatibilitySeverity.Blocker, Code = OctopusImportPreviewDiagnosticCodes.BuiltInFeedReferenced, Message = OctopusBuiltInFeeds.ReferencedMessage }] },
                new OctopusImportResourceResultDto { SourceId = suffixedB, SourceType = "Feed", SourceName = "Mismatched B", PreviewAction = OctopusImportPreviewAction.Blocked, OutcomeState = OctopusImportResourceOutcomeState.Blocked, Diagnostics = [new OctopusImportDiagnosticDto { Severity = OctopusImportCompatibilitySeverity.Blocker, Code = OctopusImportPreviewDiagnosticCodes.BuiltInFeedReferenced, Message = OctopusBuiltInFeeds.ReferencedMessage }] },
                new OctopusImportResourceResultDto { SourceId = "Releases-1", SourceType = "Release", SourceName = "1.0.0", PreviewAction = OctopusImportPreviewAction.Create, OutcomeState = OctopusImportResourceOutcomeState.Pending }
            ]
        };

        var validation = new OctopusImportPreviewValidator().Validate(graph, plan, new OctopusImportConflictDiscoveryResult([]), preview);

        validation.Diagnostics.ShouldContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.BuiltInFeedEquivalentMissing && d.SourceId == "Releases-1");
    }

    [Fact]
    public async Task SingleSuffixedReleaseReferenceToBareBuiltInFeed_ReusesWithoutMissingFeedBlocker()
    {
        const string suffixedId = "feeds-builtin-0123456789ABCDEF0123456789ABCDEF";
        var plan = await Space()
            .Feed("feeds-builtin", "Octopus Server (built-in)", "BuiltIn")
            .Channel("Channels-1", ProjectId, "Default")
            .ReleaseWithPackage("Releases-1", ProjectId, "Channels-1", "1.0.0", "deploy", suffixedId)
            .ExistingBuiltInFeed(99)
            .PlanAsync();

        plan.Resource("feeds-builtin").PreviewAction.ShouldBe(OctopusImportPreviewAction.ReuseExisting);
        plan.Resource("feeds-builtin").DestinationId.ShouldBe(99);
        plan.Validation.Diagnostics.ShouldNotContain(d =>
            d.Code == OctopusImportPreviewDiagnosticCodes.BuiltInFeedEquivalentMissing
            || d.Code == OctopusImportConfirmationDiagnosticCodes.MissingReleasePackageFeedMapping);
        plan.BlocksConfirmation.ShouldBeFalse(Describe(plan));
    }

    [Fact]
    public async Task KubernetesContainersStepUsingBuiltInFeed_BlockedEvenWhenSquidBuiltInFeedExists()
    {
        var containersAction = new
        {
            Id = "k8s-1",
            Name = "Deploy web container",
            ActionType = "Octopus.KubernetesDeployContainers",
            Packages = new[] { new { Id = "pkg-1", Name = "web", PackageId = "my-org/web", FeedId = "feeds-builtin" } },
            Properties = new Dictionary<string, string>
            {
                ["Octopus.Action.KubernetesContainers.Containers"] = "[{\"Name\":\"web\",\"PackageId\":\"my-org/web\",\"FeedId\":\"feeds-builtin\"}]"
            }
        };

        var plan = await Space(containersAction, PackageScriptAction("deploy-script", "feeds-builtin"))
            .ExistingBuiltInFeed(99)
            .PlanAsync();

        plan.Resource("feeds-builtin").PreviewAction.ShouldBe(OctopusImportPreviewAction.ReuseExisting);
        plan.Validation.Diagnostics.ShouldContain(d =>
            d.Severity == OctopusImportCompatibilitySeverity.Blocker
            && d.Code == Squid.Core.Services.OctopusImport.Mapping.Actions.OctopusImportActionMappingDiagnosticCodes.ContainerBuiltInFeedUnsupported
            && d.Message == OctopusBuiltInFeeds.ContainerBuiltInFeedMessage);
        plan.BlocksConfirmation.ShouldBeTrue();
    }

    [Fact]
    public async Task ReferenceScope_TwoSuffixedBuiltInFeeds_DoesNotResolveBareReferenceAmbiguously()
    {
        const string suffixedA = "feeds-builtin-0123456789ABCDEF0123456789ABCDEF";
        const string suffixedB = "feeds-builtin-FEDCBA9876543210FEDCBA9876543210";
        var plan = await Space(PackageScriptAction("deploy-bare", "feeds-builtin"))
            .Feed(suffixedA, "Octopus Server (built-in) A", "BuiltIn")
            .Feed(suffixedB, "Octopus Server (built-in) B", "BuiltIn")
            .ExistingBuiltInFeed(99)
            .PlanAsync();

        plan.Resource(suffixedA).PreviewAction.ShouldBe(OctopusImportPreviewAction.Skip);
        plan.Resource(suffixedB).PreviewAction.ShouldBe(OctopusImportPreviewAction.Skip);
        plan.Validation.Diagnostics.ShouldContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.BuiltInFeedEquivalentMissing);
        plan.BlocksConfirmation.ShouldBeTrue();
    }

    [Fact]
    public void ValidateReferences_SkippedMatchingSuffixedFeed_StillBlocksMissingBuiltInFeed()
    {
        const string suffixedId = "feeds-builtin-0123456789ABCDEF0123456789ABCDEF";
        var feedNode = new OctopusResourceNode(suffixedId, "Octopus Server (built-in)", OctopusResourceKind.Feed, OctopusDocumentKind.Feed, "feed.json", null, null, false, new OctopusFeedDto { Id = suffixedId, Name = "Octopus Server (built-in)", FeedType = "BuiltIn" });
        var actionNode = new OctopusResourceNode("Projects-1/action/a1", "Deploy", OctopusResourceKind.DeploymentAction, OctopusDocumentKind.DeploymentProcess, "process.json", ProjectId, "Steps-1", false, new OctopusDeploymentActionDto { Id = "a1", Name = "Deploy", ActionType = "Octopus.Script" });
        var reference = new OctopusResourceReference("Projects-1/action/a1", OctopusResourceKind.DeploymentAction, OctopusResourceReferenceKind.Feed, "feeds-builtin", OctopusResourceKind.Feed, ProjectId, true, true);
        var graph = new OctopusResourceGraph([feedNode, actionNode], [reference], [], []);
        var plan = new OctopusImportDependencyPlan([feedNode, actionNode], [], [], []);
        var preview = new OctopusImportPreviewPlanDto
        {
            GeneratedAt = DateTimeOffset.UtcNow,
            Resources =
            [
                new OctopusImportResourceResultDto { SourceId = suffixedId, SourceType = "Feed", SourceName = "Octopus Server (built-in)", PreviewAction = OctopusImportPreviewAction.Skip, OutcomeState = OctopusImportResourceOutcomeState.Skipped },
                new OctopusImportResourceResultDto { SourceId = "Projects-1/action/a1", SourceType = "DeploymentAction", SourceName = "Deploy", PreviewAction = OctopusImportPreviewAction.Create, OutcomeState = OctopusImportResourceOutcomeState.Pending }
            ]
        };

        var validation = new OctopusImportPreviewValidator().Validate(graph, plan, new OctopusImportConflictDiscoveryResult([]), preview);

        validation.Diagnostics.ShouldContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.BuiltInFeedEquivalentMissing && d.SourceId == "Projects-1/action/a1");
    }

    // ── Name conflicts ─────────────────────────────────────────────────────

    [Fact]
    public async Task UnusedResourceMatchingSeveralSquidResources_SkippedNeverRenameRequired()
    {
        var plan = await Space().Environment("Environments-9", "Shared").Existing(OctopusResourceKind.Environment, 1, "Shared").Existing(OctopusResourceKind.Environment, 2, "shared").PlanAsync();

        var environment = plan.Resource("Environments-9");
        environment.PreviewAction.ShouldBe(OctopusImportPreviewAction.Skip);
        environment.Diagnostics.Single().Code.ShouldBe(OctopusImportPreviewDiagnosticCodes.UnreferencedNameConflictSkipped);
        environment.Diagnostics.Single().Severity.ShouldBe(OctopusImportCompatibilitySeverity.Info);
        plan.BlocksConfirmation.ShouldBeFalse(Describe(plan));
    }

    [Fact]
    public async Task UsedResourceMatchingSeveralSquidResources_StillRenameRequired()
    {
        var plan = await Space(variables: [Var("project-var", "Url", "x", Scope("Environment", "Environments-9"))]).Environment("Environments-9", "Shared").Existing(OctopusResourceKind.Environment, 1, "Shared").Existing(OctopusResourceKind.Environment, 2, "shared").PlanAsync();

        plan.Resource("Environments-9").PreviewAction.ShouldBe(OctopusImportPreviewAction.RenameRequired);
        plan.BlocksConfirmation.ShouldBeTrue();
    }

    [Fact]
    public async Task UnusedResourceMatchingOneSquidResource_ReusedByName()
    {
        var plan = await Space().Feed("Feeds-9", "Maven Central", "Maven").Existing(OctopusResourceKind.Feed, 4, "Maven Central").PlanAsync();

        var feed = plan.Resource("Feeds-9");
        (feed.PreviewAction, feed.DestinationId).ShouldBe((OctopusImportPreviewAction.ReuseExisting, 4));
        plan.BlocksConfirmation.ShouldBeFalse(Describe(plan));
    }

    // An unused resource that would be written on top of a skipped one is skipped too, or confirmation would fail on it.
    [Theory]
    [InlineData("Lifecycles-9")]
    [InlineData("Accounts-9")]
    [InlineData("LibraryVariableSets-9")]
    public async Task UnusedResourceUsingASkippedResource_SkippedToo(string sourceId)
    {
        var plan = await Space()
            .Environment("Environments-9", "Shared").Existing(OctopusResourceKind.Environment, 1, "Shared").Existing(OctopusResourceKind.Environment, 2, "shared")
            .Lifecycle("Lifecycles-9", "Unused lifecycle", "Environments-9")
            .Account("Accounts-9", "Unused token", "Token", "Environments-9")
            .Library("LibraryVariableSets-9", "Unused library", Var("lib-var-1", "Url", "x", Scope("Environment", "Environments-9")))
            .PlanAsync();

        plan.Resource(sourceId).PreviewAction.ShouldBe(OctopusImportPreviewAction.Skip, Describe(plan));
        plan.Resource(sourceId).Diagnostics.ShouldContain(d => d.Code == OctopusImportPreviewDiagnosticCodes.UnreferencedResourceSkipped);
        plan.Preview.Resources.Where(r => r.SourceType == "LifecyclePhase").ShouldAllBe(r => r.PreviewAction == OctopusImportPreviewAction.Skip);
        plan.BlocksConfirmation.ShouldBeFalse(Describe(plan));
    }

    [Fact]
    public async Task UsedLifecycle_ItsEnvironmentIsUsedToo_NeverSkipped()
    {
        var plan = await new OctopusImportScenario().ProjectOnLifecycle(ProjectId, "Web", "Lifecycles-1").Lifecycle("Lifecycles-1", "Main", "Environments-1").Environment("Environments-1", "Dev").Existing(OctopusResourceKind.Environment, 1, "Dev").Existing(OctopusResourceKind.Environment, 2, "dev").PlanAsync();

        plan.Resource("Environments-1").PreviewAction.ShouldBe(OctopusImportPreviewAction.RenameRequired);
        plan.Resource("Lifecycles-1").PreviewAction.ShouldBe(OctopusImportPreviewAction.Create);
    }

    // ── Repeat imports and grouping ────────────────────────────────────────

    // Nothing is recorded for a skipped resource, so a repeat import skips it again with the same reason and writes nothing.
    [Theory]
    [InlineData(UnwritableCase.MavenFeed, "Feeds-9")]
    [InlineData(UnwritableCase.AzureSubscriptionAccount, "Accounts-9")]
    [InlineData(UnwritableCase.LibraryWithTenantTagScope, "LibraryVariableSets-9")]
    public async Task RepeatImport_SkippedAgainSameReason_EverythingElseAlreadyImported(UnwritableCase unwritable, string sourceId)
    {
        var scenario = Unwritable(unwritable, used: false).ExportedFromSpace(OctopusImportScenario.SuffixedExportSpaceId);
        var first = await scenario.PlanAsync();

        var second = await scenario.ImportedAs(first).PlanAsync();

        second.Resource(sourceId).PreviewAction.ShouldBe(OctopusImportPreviewAction.Skip);
        second.Resource(sourceId).Diagnostics.Select(d => d.Message).ShouldBe(first.Resource(sourceId).Diagnostics.Select(d => d.Message));
        second.Preview.Resources.ShouldNotContain(r => OctopusImportPreviewActions.WritesDestination(r.PreviewAction), Describe(second));
        second.BlocksConfirmation.ShouldBeFalse(Describe(second));
    }

    [Fact]
    public async Task ManyUnusedUnsupportedResources_OneWarningPerKind_NamesCapped()
    {
        var scenario = Space();

        foreach (var index in Enumerable.Range(10, 12))
            scenario.Feed($"Feeds-{index}", $"Maven {index}", "Maven");

        scenario.Account("Accounts-9", "Legacy Azure", "AzureSubscription");

        var plan = await scenario.PlanAsync();

        var grouped = plan.Preview.Diagnostics.Where(d => d.Code == OctopusImportPreviewDiagnosticCodes.UnreferencedResourcesSkipped).ToList();
        grouped.Select(d => d.ResourceType).ShouldBe(["Account", "Feed"]);
        grouped[1].Message.ShouldStartWith("12 Octopus Feed resource(s)");
        grouped[1].Message.ShouldContain("Maven 10, Maven 11");
        grouped[1].Message.ShouldEndWith("and 2 more.");
        plan.Preview.Resources.Where(r => r.SourceType == "Feed").SelectMany(r => r.Diagnostics).ShouldAllBe(d => d.Severity == OctopusImportCompatibilitySeverity.Info);
    }

    [Fact]
    public async Task UnsupportedKinds_OneWarningPerKind()
    {
        var plan = await Space().Machine("Machines-1", "web-01", "web").Machine("Machines-2", "web-02", "web").PlanAsync();

        var grouped = plan.Preview.Diagnostics.Single(d => d.Code == OctopusImportPreviewDiagnosticCodes.UnsupportedResourcesDetected);
        (grouped.Severity, grouped.ResourceType).ShouldBe((OctopusImportCompatibilitySeverity.Warning, "Machine"));
        grouped.Message.ShouldStartWith("2 Octopus Machine resource(s) are not imported by Squid");
        grouped.Message.ShouldContain("web-01, web-02");
    }

    // ── Scenario ───────────────────────────────────────────────────────────

    private static OctopusImportScenario Space(params object[] actions) => Space(variables: [], actions: actions);

    private static OctopusImportScenario Space(object[] variables, object[] actions = null, string[] libraryIds = null)
        => new OctopusImportScenario().Project(ProjectId, "Web", libraryIds ?? [], variables, actions ?? []);

    private static OctopusImportScenario Unwritable(UnwritableCase unwritable, bool used)
    {
        var libraryIds = used ? new[] { "LibraryVariableSets-9" } : [];

        return unwritable switch
        {
            UnwritableCase.MavenFeed => Space(variables: [], actions: used ? [PackageScriptAction("deploy-package", "Feeds-9")] : []).Feed("Feeds-9", "Unused Maven", "Maven"),
            UnwritableCase.AzureSubscriptionAccount => Space().Account("Accounts-9", "Unused Azure", "AzureSubscription"),
            UnwritableCase.LibraryWithTenantTagScope => Space(variables: [], libraryIds: libraryIds).Library("LibraryVariableSets-9", "Unused tenant library", Var("lib-var-1", "Region", "eu", Scope("TenantTag", "Regions/EU"))),
            UnwritableCase.LibraryWithAccountVariable => Space(variables: [], libraryIds: libraryIds).Library("LibraryVariableSets-9", "Unused aws library", TypedVar("lib-var-1", "Aws", "AmazonWebServicesAccount", "Accounts-1")),
            _ => Space(variables: [], libraryIds: libraryIds).Machine("Machines-1", "web-01", "web").Library("LibraryVariableSets-9", "Unused machine library", Var("lib-var-1", "Port", "80", Scope("Machine", "Machines-1")))
        };
    }

    private static string Describe(ScenarioResult plan)
        => string.Join("; ", plan.Preview.Resources.Select(r => $"{r.SourceType}:{r.SourceId}={r.PreviewAction}")) + " | " + string.Join("; ", plan.AllDiagnostics.Where(d => d.Severity != OctopusImportCompatibilitySeverity.Info).Select(d => $"{d.Code}:{d.SourceId}"));
}
