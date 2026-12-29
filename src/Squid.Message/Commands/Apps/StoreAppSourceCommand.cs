using System.Text.Json.Serialization;
using Squid.Message.Attributes;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Enums;
using Squid.Message.Models.BuiltInPackages;
using Squid.Message.Response;

namespace Squid.Message.Commands.Apps;

/// <summary>
/// Stores what a run fetched from a repository as a version, with where it came from. Sent by the run alone, as whoever started it, and not exposed via a controller: a request that could name an origin could make one up.
/// </summary>
[RequiresPermission(Permission.FeedEdit, UnlessNamed = nameof(ProjectId))]
[RequiresPermission(Permission.ProcessEdit)]
[HumanOnly]
[MessageSummary("Store what was fetched from a repository as a version of an app's package.")]
[NotPlannable("its body is the package stream, which a plan cannot hash and send again")]
[ChangeRisk(ChangeRisk.Medium)]
public class StoreAppSourceCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    /// <summary>The app this is a new version of; its own package is used then. Left out for a new app.</summary>
    [ResourceScope(ResourceKind.Project)]
    public int? ProjectId { get; set; }

    /// <summary>The package of a new app.</summary>
    public string PackageId { get; set; }

    /// <summary>Nobody named that package: it takes the version only when its newest one came from the same folder of the same repository, or when it has none.</summary>
    public bool PackageNamedBySquid { get; set; }

    public PackageOrigin Origin { get; set; }

    public long SizeBytes { get; set; }

    [JsonIgnore]
    public Stream Content { get; set; }
}

public class StoreAppSourceResponse : SquidResponse<PushBuiltInPackageResponseData>
{
}
