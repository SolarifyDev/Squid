using Squid.Message.Attributes;
using Squid.Message.Enums;

namespace Squid.Message.Models.Deployments.Runbook;

public class UpdateRunbookModel
{
    public string Name { get; set; }

    public string Description { get; set; }

    public List<string> Tags { get; set; } = new();

    // Omit to preserve the policy. An empty list permits all otherwise eligible environments.
    [ResourceScopeExempt("The setting edits the scoped Runbook. The service validates that the listed environments belong to its space.")]
    [ReferencesResource(ResourceKind.Environment)]
    public int[] AllowedEnvironmentIds { get; set; }

    // Omit to preserve the setting. Default inherits the space's policy.
    public RunbookRunRetentionPolicy RunRetentionPolicy { get; set; }
}
