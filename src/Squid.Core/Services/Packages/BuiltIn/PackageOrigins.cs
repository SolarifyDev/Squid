using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Squid.Message.Models.BuiltInPackages;

namespace Squid.Core.Services.Packages.BuiltIn;

/// <summary>Makes a <see cref="PackageOrigin"/> and turns it into the JSON column that stores it, and back.</summary>
public static partial class PackageOrigins
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    /// <summary>What a push says about itself. A commit that is none is left out, never a reason to refuse the push: the version rule alone decides whether it needs one.</summary>
    public static PackageOrigin OfUpload(string gitSha, string sha256) => new() { Kind = PackageOriginKinds.Upload, Commit = CommitOf(gitSha), Sha256 = sha256 };

    public static string Serialize(PackageOrigin origin) => origin == null ? null : JsonSerializer.Serialize(origin, Json);

    /// <summary>The origin of the file with this SHA-256; null when none is stored, or when it describes a file that has been overwritten since.</summary>
    public static PackageOrigin Read(string json, string sha256)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;

        var origin = JsonSerializer.Deserialize<PackageOrigin>(json, Json);

        return origin?.Sha256 == sha256 ? origin : null;
    }

    private static string CommitOf(string gitSha)
    {
        var commit = gitSha?.Trim() ?? string.Empty;

        return CommitId().IsMatch(commit) ? commit.ToLowerInvariant() : null;
    }

    [GeneratedRegex(@"\A[0-9a-fA-F]{7,64}\z")]
    private static partial Regex CommitId();
}
