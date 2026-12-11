using System.Text.Json.Nodes;
using Squid.Core.Services.Deployments.ExternalFeeds;
using Squid.Message.Attributes;
using Squid.Message.Commands.Deployments.ExternalFeed;
using Squid.Message.Constants;
using Squid.Message.Models.ResourceTypes;

namespace Squid.Core.Services.ResourceTypes.Catalogs;

/// <summary>
/// The feed types a feed is created as: the names the feed pages offer, with the other spellings the server reads the same way (imported feeds,
/// older pages) as aliases. The server classifies a type by the words in it (<c>PackageFeedKinds</c>, <c>DockerRegistryAuthHelper</c>); guard tests
/// pin that each entry is classified as its group says and that every package source and strategy handles some entry. The body fields are the
/// create command's own (whether one is secret is read from it). Of the property keys (<see cref="ExternalFeedProperties"/>), only those the server
/// reads are plain fields; the ones only the feed pages write and show are <c>Informational</c>, with no default claimed (a guard test scans the
/// server's sources for their readers). The built-in feed is not here: it exists in every space, is never created, and an edit of it keeps its
/// type and properties as stored.
/// </summary>
public sealed class FeedTypeCatalog : IResourceTypeCatalog
{
    public const string PropertiesLocation = "properties";

    /// <summary>How the server treats a feed type: which properties it takes and what its credentials are.</summary>
    public enum FeedGroup { ContainerRegistry, AwsContainerRegistry, NuGet, GitHub, Maven, Helm, Generic, AwsS3 }

    private sealed record Entry(string Type, FeedGroup Group, string Summary, string DefaultUri, params string[] Aliases);

    private static readonly Entry[] Entries =
    [
        new("Docker Container Registry", FeedGroup.ContainerRegistry, "Docker Hub or any registry that speaks the Docker v2 API.", "https://index.docker.io", "Docker", "Docker Registry"),
        new("AWS Elastic Container Registry", FeedGroup.AwsContainerRegistry, "Private images in Amazon ECR, signed in with an AWS access key.", "https://123456789012.dkr.ecr.us-east-1.amazonaws.com", "AWS ECR Feed"),
        new("Azure Container Registry", FeedGroup.ContainerRegistry, "Images in an Azure Container Registry.", "https://myregistry.azurecr.io"),
        new("Google Container Registry", FeedGroup.ContainerRegistry, "Images in Google Container or Artifact Registry.", "https://gcr.io"),
        new("OCI Registry", FeedGroup.ContainerRegistry, "Helm charts and artifacts stored in an OCI registry.", "oci://registry-1.docker.io", "OCI Registry Feed"),
        new("NuGet Feed", FeedGroup.NuGet, "NuGet packages from nuget.org, a private server or a folder.", "https://api.nuget.org/v3/index.json", "NuGet"),
        new("Maven Feed", FeedGroup.Maven, "Java artifacts from Maven Central or a private repository.", "https://repo1.maven.org/maven2", "Maven"),
        new("Helm Feed", FeedGroup.Helm, "Helm charts from a chart repository.", "https://charts.example.com", "Helm"),
        new("GitHub Repository Feed", FeedGroup.GitHub, "Release assets and tags from GitHub repositories.", "https://api.github.com", "GitHub", "GitHub Container Registry"),
        new("Artifactory Generic Feed", FeedGroup.Generic, "Files from an Artifactory generic repository.", "https://artifactory.example.com/artifactory/generic-local"),
        new("AWS S3 Bucket Feed", FeedGroup.AwsS3, "Files stored in Amazon S3 buckets.", null)
    ];

    private readonly Lazy<IReadOnlyList<ResourceTypeDto>> _types = new(() => Entries.Select(Describe).ToList());

    public string Kind => ResourceTypeKinds.Feeds;

    public string Summary => "Package feed types: the fields each one takes (feedUri, username, password and its properties) and which are secret.";

    public string Discriminator => "feedType";

    public IReadOnlyList<ResourceTypeDto> Types => _types.Value;

    /// <summary>The group of the catalog type <paramref name="type"/> (its name or an alias, ordinal); null when it is not in the catalog.</summary>
    public static FeedGroup? GroupOf(string type) => Entries.FirstOrDefault(e => e.Type == type || e.Aliases.Contains(type))?.Group;

    private static ResourceTypeDto Describe(Entry entry)
    {
        var value = JsonValue.Create(entry.Type);
        var fields = BodyFields(entry).Concat(PropertyFields(entry.Group)).ToList();

        return new ResourceTypeDto { Type = entry.Type, Value = value, Summary = entry.Summary, Aliases = entry.Aliases.Length == 0 ? null : [.. entry.Aliases], Fields = fields, Example = ResourceTypeCatalogs.Example("feedType", value, fields) };
    }

    // ── Body fields ─────────────────────────────────────────────────────────

    private static IEnumerable<ResourceFieldSpec> BodyFields(Entry entry)
    {
        var aws = entry.Group is FeedGroup.AwsContainerRegistry or FeedGroup.AwsS3;

        yield return Body(nameof(CreateExternalFeedCommand.FeedUri), entry.DefaultUri != null, "Where the feed lives: its URL (a folder path for NuGet).", entry.DefaultUri);
        yield return Body(nameof(CreateExternalFeedCommand.Username), false, aws ? "The AWS access key ID." : UsernameHelp(entry.Group), aws ? "AKIAIOSFODNN7EXAMPLE" : null);
        yield return Body(nameof(CreateExternalFeedCommand.Password), false, aws ? "The AWS secret access key (on an update: passwordNewValue; left out keeps it)." : PasswordHelp(entry.Group), null);
    }

    private static string UsernameHelp(FeedGroup group) => group switch
    {
        FeedGroup.GitHub => "Leave empty when signing in with a token alone.",
        FeedGroup.ContainerRegistry => "The user name; _json_key to sign in with a Google Cloud JSON key; empty for anonymous access.",
        _ => "The user name, when the feed needs one."
    };

    private static string PasswordHelp(FeedGroup group) => group switch
    {
        FeedGroup.GitHub => "A personal access token, for private repositories (on an update: passwordNewValue; left out keeps it).",
        FeedGroup.ContainerRegistry => "The password, access token or Google Cloud JSON key (on an update: passwordNewValue; left out keeps it).",
        _ => "The password or API key, when the feed needs one (on an update: passwordNewValue; left out keeps it)."
    };

    // Whether a body field is secret is the create command's own [SecretField], never a second list.
    private static ResourceFieldSpec Body(string property, bool required, string help, string example)
    {
        var secret = typeof(CreateExternalFeedCommand).GetProperty(property)!.IsDefined(typeof(SecretFieldAttribute));

        return new ResourceFieldSpec { Name = char.ToLowerInvariant(property[0]) + property[1..], Type = ResourceTypeCatalogs.StringType, Required = required, Secret = secret, Help = help, Example = secret ? ResourceTypeCatalogs.SecretMarker("Feed password") : example == null ? null : JsonValue.Create(example) };
    }

    // ── Properties ──────────────────────────────────────────────────────────

    private static IEnumerable<ResourceFieldSpec> PropertyFields(FeedGroup group) => group switch
    {
        FeedGroup.ContainerRegistry => Registry(),
        FeedGroup.AwsContainerRegistry => [Informational(ExternalFeedProperties.RegionKey, ResourceTypeCatalogs.StringType, "The AWS region of the registry, as the feed page shows it."), .. Registry()],
        FeedGroup.NuGet => [Informational(ExternalFeedProperties.EnhancedModeKey, ResourceTypeCatalogs.BooleanType, "Whether the feed page shows the extended NuGet API as on."), .. Retry()],
        FeedGroup.GitHub or FeedGroup.Maven => Retry(),
        _ => []
    };

    private static ResourceFieldSpec[] Registry() =>
    [
        Property(ExternalFeedProperties.ApiVersionKey, ResourceTypeCatalogs.StringType, "The registry API version, v1 or v2; empty detects it."),
        Property(ExternalFeedProperties.RegistryPathKey, ResourceTypeCatalogs.StringType, "A path under the registry the images live in, when there is one.")
    ];

    private static ResourceFieldSpec[] Retry() =>
    [
        Informational(ExternalFeedProperties.DownloadAttemptsKey, ResourceTypeCatalogs.IntegerType, "How many download attempts the feed page shows."),
        Informational(ExternalFeedProperties.DownloadRetryBackoffSecondsKey, ResourceTypeCatalogs.IntegerType, "Seconds between download attempts, as the feed page shows them.")
    ];

    private static ResourceFieldSpec Property(string key, string type, string help) => new() { Name = key, In = PropertiesLocation, Type = type, Help = help };

    private static ResourceFieldSpec Informational(string key, string type, string help) => new() { Name = key, In = PropertiesLocation, Type = type, Help = help, Informational = true };
}
