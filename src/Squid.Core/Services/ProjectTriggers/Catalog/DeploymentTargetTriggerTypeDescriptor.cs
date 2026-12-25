using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.Core.Services.ProjectTriggers.Catalog;

public sealed class DeploymentTargetTriggerTypeDescriptor : IProjectTriggerTypeDescriptor
{
    private static readonly string[] DefaultEventCategories =
    [
        DeploymentTargetTriggerConfiguration.MachineEnabled,
        DeploymentTargetTriggerConfiguration.MachineFoundHealthy,
        DeploymentTargetTriggerConfiguration.MachineFoundWithWarnings
    ];

    private static readonly string[] AllEventCategories =
    [
        DeploymentTargetTriggerConfiguration.MachineEnabled,
        DeploymentTargetTriggerConfiguration.MachineFoundHealthy,
        DeploymentTargetTriggerConfiguration.MachineFoundWithWarnings,
        DeploymentTargetTriggerConfiguration.MachineCreated,
        DeploymentTargetTriggerConfiguration.MachineDeploymentRelatedPropertyModified,
        DeploymentTargetTriggerConfiguration.MachineDisabled,
        DeploymentTargetTriggerConfiguration.MachineFoundUnavailable
    ];

    public string TriggerType => ProjectTriggerTypes.DeploymentTarget;

    public IReadOnlyList<ProjectTriggerTypeSpec> DescribeAll()
    {
        var examples = BuildExamples();

        return
        [
            new ProjectTriggerTypeSpec
            {
                TriggerType = ProjectTriggerTypes.DeploymentTarget,
                ActionType = ProjectTriggerActions.AutoDeploy,
                DisplayName = "Deployment Target: Auto-Deploy",
                Summary = "Automatically deploy the latest successful release to deployment targets when they become available.",
                SchemaVersion = 1,
                RequiredPermissions = ["ProjectEdit", "DeploymentCreate", "DeploymentView", "EnvironmentView"],
                Constraints =
                [
                    "Requires schemaVersion = 1.",
                    "Requires an untenanted project (tenantedDeploymentMode must be Untenanted or unset).",
                    "eventType, when supplied, must be MachineBecameAvailable.",
                    "environmentIds must be distinct positive integers in the project's space; an empty array matches all authorized environments.",
                    "tags entries cannot be blank (legacy alias 'roles' is normalized to 'tags'); an empty array matches any tag.",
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
                        Path = "eventType",
                        Type = "string",
                        Default = DeploymentTargetTriggerConfiguration.MachineBecameAvailable,
                        AllowedValues = [DeploymentTargetTriggerConfiguration.MachineBecameAvailable],
                        Help = "Machine lifecycle event type to react to."
                    },
                    new ProjectTriggerConfigFieldSpec
                    {
                        Path = "eventCategories",
                        Type = "string[]",
                        Default = $"[{string.Join(", ", DefaultEventCategories)}]",
                        AllowedValues = AllEventCategories,
                        Help = "Machine event categories that trigger auto-deploy. Empty defaults to MachineEnabled, MachineFoundHealthy, and MachineFoundWithWarnings."
                    },
                    new ProjectTriggerConfigFieldSpec
                    {
                        Path = "environmentIds",
                        Type = "integer[]",
                        Default = "[]",
                        Help = "Distinct positive environment IDs to scope auto-deploy to. Empty matches all environments the execution user can deploy to."
                    },
                    new ProjectTriggerConfigFieldSpec
                    {
                        Path = "tags",
                        Type = "string[]",
                        Default = "[]",
                        Aliases = ["roles"],
                        Help = "Non-empty target tags (roles) to match on incoming targets. Empty matches targets with any tags."
                    },
                    new ProjectTriggerConfigFieldSpec
                    {
                        Path = "shouldRedeploy",
                        Type = "boolean",
                        Default = "false",
                        Help = "When true, redeploys even if the latest deployment to the environment already succeeded on the target."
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
            ["eventType"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray(DeploymentTargetTriggerConfiguration.MachineBecameAvailable), ["default"] = DeploymentTargetTriggerConfiguration.MachineBecameAvailable },
            ["eventCategories"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string", ["enum"] = ToArray(AllEventCategories) } },
            ["environmentIds"] = new JsonObject { ["type"] = "array", ["uniqueItems"] = true, ["items"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1 } },
            ["tags"] = new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string", ["minLength"] = 1 } },
            ["shouldRedeploy"] = new JsonObject { ["type"] = "boolean", ["default"] = false }
        },
        ["required"] = new JsonArray("schemaVersion"),
        ["additionalProperties"] = false
    });

    private static IReadOnlyList<ProjectTriggerConfigExampleDto> BuildExamples() =>
    [
        new("Scoped environment and tags", "Auto-deploy to environment #1 for targets tagged 'web' when they become enabled or healthy.", JsonSerializer.SerializeToElement(new JsonObject
        {
            ["schemaVersion"] = 1,
            ["eventType"] = DeploymentTargetTriggerConfiguration.MachineBecameAvailable,
            ["eventCategories"] = ToArray(DefaultEventCategories),
            ["environmentIds"] = new JsonArray(1),
            ["tags"] = new JsonArray("web"),
            ["shouldRedeploy"] = false
        })),
        new("All authorized environments", "Auto-deploy across all authorized environments in the project's space using default availability categories.", JsonSerializer.SerializeToElement(new JsonObject
        {
            ["schemaVersion"] = 1,
            ["eventType"] = DeploymentTargetTriggerConfiguration.MachineBecameAvailable,
            ["eventCategories"] = new JsonArray(),
            ["environmentIds"] = new JsonArray(),
            ["tags"] = new JsonArray(),
            ["shouldRedeploy"] = true
        }))
    ];

    private static JsonArray ToArray(IEnumerable<string> values)
    {
        var array = new JsonArray();

        foreach (var value in values) array.Add(value);

        return array;
    }
}
