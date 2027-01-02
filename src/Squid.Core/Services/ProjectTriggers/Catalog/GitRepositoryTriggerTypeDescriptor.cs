using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.Core.Services.ProjectTriggers.Catalog;

public sealed class GitRepositoryTriggerTypeDescriptor : IProjectTriggerTypeDescriptor
{
    private static readonly IReadOnlyList<ProjectTriggerTypeSpec> Specs = BuildAll();

    public string TriggerType => ProjectTriggerTypes.GitRepository;

    public IReadOnlyList<ProjectTriggerTypeSpec> DescribeAll() => Specs;

    private static IReadOnlyList<ProjectTriggerTypeSpec> BuildAll()
    {
        var examples = BuildExamples();

        return
        [
            new ProjectTriggerTypeSpec
            {
                TriggerType = ProjectTriggerTypes.GitRepository,
                ActionType = ProjectTriggerActions.CreateRelease,
                DisplayName = "Git Repository: Create Release",
                Summary = "Poll one or more HTTPS Git repository branches and create a release automatically when matching file paths change.",
                SchemaVersion = 1,
                RequiredPermissions = ["ProjectEdit", "ProjectView", "ReleaseCreate"],
                Constraints =
                [
                    "Requires schemaVersion = 1.",
                    "channelId must be a positive integer identifying a channel of the project.",
                    "Discover repositories referenced by the deployment process with squid_call_read ProjectTrigger_GetGitTriggerSources (routeValues.projectId).",
                    "repositories must contain between 1 and 10 unique (url, branch) entries.",
                    "url must be an absolute https:// URL without embedded credentials, query string, or fragment; branch must be a short branch name (not refs/heads/...).",
                    "accountId is optional; when supplied it must reference an existing non-environment-scoped Token or Username/Password account in the space (requires AccountView permission and matching GitSource:CredentialOrigins).",
                    "includePaths and excludePaths each accept up to 100 relative Git glob patterns (no leading '/' or '\\', max 512 chars each).",
                    "The first poll establishes the Git baseline; later commits matching the path filters create a release in the selected channel.",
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
                        Help = "Channel ID in this project that receives releases created by matching commits."
                    },
                    new ProjectTriggerConfigFieldSpec
                    {
                        Path = "repositories",
                        Type = "array<object>",
                        Required = ProjectTriggerFieldRequirement.Always,
                        Help = "1 to 10 HTTPS Git repositories and branches to watch."
                    },
                    new ProjectTriggerConfigFieldSpec
                    {
                        Path = "repositories[].url",
                        Type = "string",
                        Required = ProjectTriggerFieldRequirement.Always,
                        Help = "Absolute HTTPS clone URL without embedded user info, query string, or fragment."
                    },
                    new ProjectTriggerConfigFieldSpec
                    {
                        Path = "repositories[].branch",
                        Type = "string",
                        Required = ProjectTriggerFieldRequirement.Always,
                        Help = "Short branch name (for example 'main')."
                    },
                    new ProjectTriggerConfigFieldSpec
                    {
                        Path = "repositories[].accountId",
                        Type = "integer",
                        Required = ProjectTriggerFieldRequirement.Optional,
                        Help = "Optional positive ID of a Git credential account in the project's space for private repositories."
                    },
                    new ProjectTriggerConfigFieldSpec
                    {
                        Path = "repositories[].includePaths",
                        Type = "string[]",
                        Default = "[]",
                        Help = "Relative Git glob patterns to include (empty includes any changed file)."
                    },
                    new ProjectTriggerConfigFieldSpec
                    {
                        Path = "repositories[].excludePaths",
                        Type = "string[]",
                        Default = "[]",
                        Help = "Relative Git glob patterns to exclude from triggering."
                    },
                    new ProjectTriggerConfigFieldSpec
                    {
                        Path = "useDefaultReleaseVersioning",
                        Type = "boolean",
                        Required = ProjectTriggerFieldRequirement.Optional,
                        Default = "false",
                        Help = "Set to true to explicitly opt into Squid's default numeric patch-increment versioning on a project imported with an Octopus versioning strategy."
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
            ["useDefaultReleaseVersioning"] = new JsonObject { ["type"] = "boolean", ["default"] = false },
            ["repositories"] = new JsonObject
            {
                ["type"] = "array",
                ["minItems"] = 1,
                ["maxItems"] = 10,
                ["items"] = new JsonObject
                {
                    ["type"] = "object",
                    ["properties"] = new JsonObject
                    {
                        ["url"] = new JsonObject { ["type"] = "string", ["format"] = "uri" },
                        ["branch"] = new JsonObject { ["type"] = "string", ["minLength"] = 1 },
                        ["accountId"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 },
                        ["includePaths"] = new JsonObject { ["type"] = "array", ["maxItems"] = 100, ["items"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 512 } },
                        ["excludePaths"] = new JsonObject { ["type"] = "array", ["maxItems"] = 100, ["items"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 512 } }
                    },
                    ["required"] = new JsonArray("url", "branch"),
                    ["additionalProperties"] = false
                }
            }
        },
        ["required"] = new JsonArray("schemaVersion", "channelId", "repositories"),
        ["additionalProperties"] = false
    });

    private static IReadOnlyList<ProjectTriggerConfigExampleDto> BuildExamples() =>
    [
        new("Public repository with path filters", "Create a release in channel #1 when commits on 'main' change files under src/ outside src/generated/.", JsonSerializer.SerializeToElement(new JsonObject
        {
            ["schemaVersion"] = 1,
            ["channelId"] = 1,
            ["repositories"] = new JsonArray
            {
                new JsonObject
                {
                    ["url"] = "https://example.com/team/app.git",
                    ["branch"] = "main",
                    ["includePaths"] = new JsonArray("src/**"),
                    ["excludePaths"] = new JsonArray("src/generated/**")
                }
            }
        }))
    ];
}
