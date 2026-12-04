namespace Squid.Message.Commands.Deployments.Process.Step;

/// <summary>The <c>see</c> hint of the messages that carry a step's actions.</summary>
public static class StepTypeHints
{
    public const string DescribeActions = "Before filling an action's actionType and properties: squid_list_step_types, then squid_describe_step_type (REST: GET /api/v2/action-types/{type}).";
}
