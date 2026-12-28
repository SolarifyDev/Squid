using System.Text.Json.Serialization;
using Squid.Message.Attributes;
using Squid.Message.Commands.BuiltInPackages;
using Squid.Message.Enums;
using Squid.Message.Response;

namespace Squid.Message.Commands.Apps;

/// <summary>
/// Stores a new version of an app's own package, for whoever may change the app but not the space's packages. The package is worked out from the app, a stored version is never overwritten, and an app
/// whose package something else uses too is refused.
/// </summary>
[RequiresPermission(Permission.ProcessEdit)]
[MessageSummary("Upload a new version of an app's own package.")]
[NotPlannable("its body is the package stream, which a plan cannot hash and send again")]
[ChangeRisk(ChangeRisk.Medium)]
public class PushAppVersionCommand : ICommand, ISpaceScoped
{
    public int? SpaceId { get; set; }

    [ResourceScope(ResourceKind.Project)]
    public int ProjectId { get; set; }

    /// <summary>Optional: taken from the package's version rule when absent.</summary>
    public string Version { get; set; }

    public string FileName { get; set; }

    /// <summary>The commit the package was built from; read by the <c>{git.sha}</c> version token.</summary>
    public string GitSha { get; set; }

    /// <summary>The size the client announced, when it did; an upload announcing more than the limit is refused before any byte is read.</summary>
    public long? DeclaredSizeBytes { get; set; }

    [JsonIgnore]
    public Stream Content { get; set; }
}

public class PushAppVersionResponse : SquidResponse<PushBuiltInPackageResponseData>
{
}
