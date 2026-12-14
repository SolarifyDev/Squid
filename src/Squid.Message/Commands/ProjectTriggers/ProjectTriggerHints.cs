namespace Squid.Message.Commands.ProjectTriggers;

/// <summary>The <c>see</c> hint of the messages that configure a project deployment trigger.</summary>
public static class ProjectTriggerHints
{
    public const string DescribeTriggerConfiguration = "Before filling triggerType, actionType and configuration: squid_list_project_trigger_types, then squid_describe_project_trigger_type (REST: GET /api/v2/project-trigger-types/{triggerType}/{actionType}).";
}
