using Squid.Message.Models.OctopusImport;

namespace Squid.Core.Services.OctopusImport.Octopus;

/// <summary>
/// Octopus's own package repositories: the built-in package repository (<c>feeds-builtin</c>, type <c>BuiltIn</c>) and
/// the project-release feed (<c>feeds-builtin-releases</c>, type <c>OctopusProject</c>). The built-in package repository
/// maps onto the destination space's Squid built-in feed (recognised by fixed id or type, never by display name; package
/// binaries are not part of the import and must be pushed to Squid separately). The project-release feed has no Squid
/// equivalent and remains excluded when unused or blocked with <see cref="ReferencedMessage"/> when referenced.
/// </summary>
public static class OctopusBuiltInFeeds
{
    public const string BuiltInFeedId = "feeds-builtin";

    public const string BuiltInFeedType = "BuiltIn";

    public const string BuiltInFeedName = "Octopus Server (built-in)";

    public const string ProjectReleaseFeedId = "feeds-builtin-releases";

    public const string ProjectReleaseFeedType = "OctopusProject";

    public static IReadOnlyList<string> FeedTypes { get; } = [BuiltInFeedType, ProjectReleaseFeedType];

    // The fixed ids Octopus gives them in every space (REST and export alike, before the export suffix).
    public static IReadOnlyList<string> FeedIds { get; } = [BuiltInFeedId, ProjectReleaseFeedId];

    public const string ReferencedMessage = "This uses Octopus's built-in project-release feed, which Squid cannot import (Squid has no equivalent). Push the packages to an external feed (NuGet, Docker, Helm or GitHub) or Squid's built-in feed, point the step at that feed, and import again.";

    public const string NonStandardBuiltInMessage = "This uses a reserved or non-standard Octopus built-in feed configuration that Squid cannot map automatically. Verify its feed type in Octopus or point the step at an external feed, and import again.";

    public const string ExcludedMessage = "Octopus's built-in package repository is not imported because no imported project uses it.";

    public const string EquivalentMissingMessage = "Octopus's built-in package repository maps to this space's Squid built-in feed, which does not exist in the destination. Restore the Squid built-in feed (it is seeded at server start-up) before importing.";

    public const string PackagesNotMigratedMessage = "Octopus's built-in package repository maps to this space's Squid built-in feed, but package files are not included in the import. Push the packages to Squid's built-in feed before redeploying.";

    public const string HelmBuiltInFeedMessage = "Octopus Helm steps using Octopus's built-in package repository cannot be imported because Squid's Helm step requires an external chart repository URL (Squid's built-in feed has no repository URI). Push the chart to an external Helm or OCI feed, point the step at that feed, and import again.";

    public const string ContainerBuiltInFeedMessage = "Octopus Kubernetes container steps using Octopus's built-in package repository cannot be imported because Squid's built-in feed is not a container registry (it has no registry URI). Push the container image to an external Docker or OCI registry feed, point the container at that feed, and import again.";

    public static bool IsBuiltInType(string feedType)
        => !string.IsNullOrWhiteSpace(feedType) && FeedTypes.Contains(feedType.Trim(), StringComparer.OrdinalIgnoreCase);

    public static bool IsBuiltInId(string feedId)
        => !string.IsNullOrWhiteSpace(feedId) && FeedIds.Contains(OctopusImportSourceIds.StripExportSuffix(feedId.Trim()), StringComparer.OrdinalIgnoreCase);

    public static bool IsBuiltInPackageRepositoryId(string feedId)
        => !string.IsNullOrWhiteSpace(feedId)
           && string.Equals(OctopusImportSourceIds.StripExportSuffix(feedId.Trim()), BuiltInFeedId, StringComparison.OrdinalIgnoreCase);

    public static bool IsBuiltInPackageRepositoryType(string feedType)
        => !string.IsNullOrWhiteSpace(feedType)
           && string.Equals(feedType.Trim(), BuiltInFeedType, StringComparison.OrdinalIgnoreCase);

    public static bool HasSquidEquivalent(string feedId, string feedType = null)
        => IsBuiltInPackageRepositoryId(feedId)
           && (string.IsNullOrWhiteSpace(feedType) || IsBuiltInPackageRepositoryType(feedType));

    public static bool HasSquidEquivalent(OctopusResourceNode resource)
        => resource?.Kind == OctopusResourceKind.Feed
           && HasSquidEquivalent(resource.SourceId, resource.GetSource<OctopusFeedDto>()?.FeedType);

    public static string BlockedMessage(string feedId, string feedType)
        => IsBuiltInPackageRepositoryType(feedType)
           || (IsBuiltInPackageRepositoryId(feedId) && !IsBuiltInType(feedType))
            ? NonStandardBuiltInMessage
            : ReferencedMessage;
}
