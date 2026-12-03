using System.Text.Json.Serialization;
using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Enums.BuiltInPackages;
using Squid.Message.Models.BuiltInPackages;
using Squid.Message.Response;

namespace Squid.Message.Commands.BuiltInPackages;

/// <summary>Pushes a .zip or .tar.gz to the space's built-in feed. Needs <see cref="Permission.FeedEdit"/>: Squid has no separate push permission.</summary>
[RequiresPermission(Permission.FeedEdit)]
[SpaceLevelResource("feeds and packages are space-level infrastructure")]
[MessageSummary("Push a package to the built-in feed of the current space.")]
[NotPlannable("its body is the package stream, which a plan cannot hash and send again")]
[ChangeRisk(ChangeRisk.Medium)]
public class PushBuiltInPackageCommand : ICommand, ISpaceScoped
{
    public int SpaceId { get; set; }
    int? ISpaceScoped.SpaceId => SpaceId;

    /// <summary>Optional: read from <see cref="FileName"/> (<c>PackageId.Version.ext</c>) when absent.</summary>
    public string PackageId { get; set; }

    /// <summary>Optional: taken from the package's version rule when absent.</summary>
    public string Version { get; set; }

    /// <summary>Allows overwriting an existing version that no release uses.</summary>
    public bool Replace { get; set; }

    /// <summary>
    /// Optional, off by default: an ephemeral upload. The stored file is removed once no deployment that uses the version is still running (whether it succeeded,
    /// failed or was cancelled; never while one is paused). The version row, its releases and their deployment history stay; redeploying needs the same file uploaded
    /// again. A push whose content the latest version already holds never changes a kept version into an ephemeral one.
    /// </summary>
    public bool DeleteAfterDeploy { get; set; }

    public string FileName { get; set; }

    /// <summary>The commit the package was built from; read by the <c>{git.sha}</c> version token.</summary>
    public string GitSha { get; set; }

    public BuiltInPackageSource Source { get; set; }

    /// <summary>The size the client announced, when it did; a push announcing more than the limit is refused before any byte is read.</summary>
    public long? DeclaredSizeBytes { get; set; }

    [JsonIgnore]
    public Stream Content { get; set; }
}

public class PushBuiltInPackageResponse : SquidResponse<PushBuiltInPackageResponseData>
{
}

public class PushBuiltInPackageResponseData
{
    public BuiltInPackageVersionDto Package { get; set; }

    /// <summary>True when the latest version already held these exact bytes: nothing was stored and no version number was used.</summary>
    public bool Deduplicated { get; set; }

    /// <summary>True when an existing version was overwritten.</summary>
    public bool Replaced { get; set; }

    /// <summary>True when the version's file had been removed after its deployments and this push stored the same content again, so its releases can be deployed again.</summary>
    public bool Restored { get; set; }
}
