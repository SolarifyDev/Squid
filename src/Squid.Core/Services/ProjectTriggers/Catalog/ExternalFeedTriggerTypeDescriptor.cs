using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.Core.Services.ProjectTriggers.Catalog;

public sealed class ExternalFeedTriggerTypeDescriptor : IProjectTriggerTypeDescriptor
{
    private static readonly IReadOnlyList<ProjectTriggerTypeSpec> Specs = BuildAll();

    public string TriggerType => ProjectTriggerTypes.ExternalFeed;

    public IReadOnlyList<ProjectTriggerTypeSpec> DescribeAll() => Specs;

    private static IReadOnlyList<ProjectTriggerTypeSpec> BuildAll()
    {
        var examples = BuildExamples();

        return
        [
            new ProjectTriggerTypeSpec
            {
                TriggerType = ProjectTriggerTypes.ExternalFeed,
                ActionType = ProjectTriggerActions.CreateRelease,
                DisplayName = "External Feed: Create Release",
                Summary = "Poll Container Registry or HTTP(S) Helm feeds and create a release automatically when a newer matching package version is published.",
                SchemaVersion = 1,
                RequiredPermissions = ["ProjectEdit", "ProjectView", "ReleaseCreate", "FeedView"],
                Constraints =
                [
                    "Requires schemaVersion = 1.",
                    "channelId must be a positive integer identifying a channel of the project.",
                    "Discover package references with squid_call_read DeploymentProcess_GetPackageReferences (routeValues.projectId, query.channelId).",
                    "sources must contain between 1 and 100 unique {actionName, packageReferenceName} entries bound to Container Registry or HTTP(S) Helm feeds in the project's space (Helm OCI references must use a Container Registry feed).",
                    "Legacy top-level actionName + packageReferenceName fields are supported only when sources is omitted.",
                    "The first poll establishes a baseline; subsequent newer versions matching channel rules create a release automatically.",
                    "Unknown JSON properties in configuration are rejected."
                ],
                Fields =
                [
                    new ProjectTriggerConfigFieldSpec
                    {
                        Path = "schemaVersion",
                        Type = "integer",
                        Required = ProjectTriggerFieldRequirement.Always,
                        AllowedValues = ["1"],
                        Help = "Configuration schema version. Must be 1."
                    },
                    new ProjectTriggerConfigFieldSpec
                    {
                        Path = "channelId",
                        Type = "integer",
                        Required = ProjectTriggerFieldRequirement.Always,
                        Help = "Channel ID in this project whose version rules evaluate candidate package versions and receive created releases."
                    },
                    new ProjectTriggerConfigFieldSpec
                    {
                        Path = "sources",
                        Type = "array<object>",
                        Required = ProjectTriggerFieldRequirement.Always,
                        Help = "1 to 100 package references to watch. Each entry names actionName and packageReferenceName from the project's enabled deployment steps."
                    },
                    new ProjectTriggerConfigFieldSpec
                    {
                        Path = "sources[].actionName",
                        Type = "string",
                        Required = ProjectTriggerFieldRequirement.Always,
                        Help = "Deployment action name (up to 200 characters) that owns the package reference."
                    },
                    new ProjectTriggerConfigFieldSpec
                    {
                        Path = "sources[].packageReferenceName",
                        Type = "string",
                        Required = ProjectTriggerFieldRequirement.Always,
                        Help = "Package reference name on the action as returned by DeploymentProcess_GetPackageReferences (for action-level packages such as Helm charts, this is the package ID; for Kubernetes containers, it is the container name, or \"\" for an unnamed container; up to 200 characters)."
                    },
                    new ProjectTriggerConfigFieldSpec
                    {
                        Path = "useDefaultReleaseVersioning",
                        Type = "boolean",
                        Required = ProjectTriggerFieldRequirement.Optional,
                        Help = "Set to true to explicitly use Squid's default release numbering on projects imported with a custom or unknown Octopus versioning strategy."
                    }
                ],
                ConfigurationSchema = BuildSchema(),
                Example = examples[0].Configuration,
                Examples = examples
            }
        ];
    }

    private static JsonElement BuildSchema() => JsonSerializer.SerializeToElement(new JsonObject
    {
        ["type"] = "object",
        ["properties"] = new JsonObject
        {
            ["schemaVersion"] = new JsonObject { ["type"] = "integer", ["enum"] = new JsonArray(1) },
            ["channelId"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 },
            ["useDefaultReleaseVersioning"] = new JsonObject { ["type"] = "boolean" },
            ["sources"] = new JsonObject
            {
                ["type"] = "array",
                ["minItems"] = 1,
                ["maxItems"] = 100,
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["actionName"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 200 },
                        ["packageReferenceName"] = new JsonObject { ["type"] = "string", ["maxLength"] = 200 }
                    },
                    ["required"] = new JsonArray("actionName", "packageReferenceName"),
                    ["additionalProperties"] = false
                }
            }
        },
        ["required"] = new JsonArray("schemaVersion", "channelId", "sources"),
        ["additionalProperties"] = false
    });

    private static IReadOnlyList<ProjectTriggerConfigExampleDto> BuildExamples() =>
    [
        new("Watch a single package reference", "Create a release in channel #1 whenever a newer version of the 'web' package on action 'Deploy' is published.", JsonSerializer.SerializeToElement(new JsonObject
        {
            ["schemaVersion"] = 1,
            ["channelId"] = 1,
            ["sources"] = new JsonArray
            {
                new JsonObject
                {
                    ["actionName"] = "Deploy",
                    ["packageReferenceName"] = "web"
                }
            }
        })),
        new("Watch a Helm chart package", "Create a release in channel #1 when the 'my-chart' Helm package on action 'Deploy Helm' updates (action-level packages use the package ID as packageReferenceName).", JsonSerializer.SerializeToElement(new JsonObject
        {
            ["schemaVersion"] = 1,
            ["channelId"] = 1,
            ["sources"] = new JsonArray
            {
                new JsonObject
                {
                    ["actionName"] = "Deploy Helm",
                    ["packageReferenceName"] = "my-chart"
                }
            }
        }))
    ];
}
