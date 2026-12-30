using System.Linq;
using Squid.Api.Assistant;
using Squid.Api.Mcp;

namespace Squid.UnitTests.Assistant;

/// <summary>The assistant's tools are derived from the annotations (read-only), never listed by hand; this pins the result, so a tool joining or leaving the set is a decision a reviewer sees.</summary>
public class AssistantToolAllowlistTests
{
    private static readonly string[] Pinned =
    [
        "squid_get_context", "squid_search_operations", "squid_describe_operation", "squid_call_read", "squid_preview_plan", "squid_apply_plan",
        "squid_list_projects", "squid_list_environments", "squid_list_releases", "squid_list_targets", "squid_get_task", "squid_get_task_log", "squid_wait_task", "squid_wait_upgrade", "squid_wait_import",
        "squid_list_interruptions", "squid_list_step_types", "squid_describe_step_type", "squid_describe_resource_type",
        "squid_plan_create_project", "squid_plan_create_release", "squid_plan_deploy", "squid_wait_upload", "squid_recommend_recipes",
        "squid_plan_enroll_target", "squid_plan_publish", "squid_list_triggers", "squid_plan_create_trigger",
        "squid_list_project_trigger_types", "squid_describe_project_trigger_type"
    ];

    [Fact]
    public void TheAllowedTools_ArePinned()
    {
        AssistantToolAllowlist.Names(McpTools.All).ShouldBe(Pinned);
    }

    [Theory]
    [InlineData(McpTools.PreparePackageUpload)]
    [InlineData(McpTools.PrepareAppUpload)]
    public void ATool_ThatChangesState_IsNeverAllowed(string name)
    {
        AssistantToolAllowlist.Allows(McpTools.Find(name)).ShouldBeFalse();
    }

    [Fact]
    public void TheApplyOfAPlan_IsTheOneAllowedTool_ThatIsNotReadOnly()
    {
        AssistantToolAllowlist.Allows(McpTools.Find(McpTools.ApplyPlan)).ShouldBeTrue();
        McpTools.All.Where(t => AssistantToolAllowlist.Allows(t) && McpToolAnnotations.Of(t).ReadOnlyHint != true).Select(t => t.Name).ShouldBe([McpTools.ApplyPlan]);
    }

    [Fact]
    public void ThePreviewOfAPlan_IsAllowed_ItWritesNothing()
    {
        AssistantToolAllowlist.Allows(McpTools.Find(McpTools.PreviewPlan)).ShouldBeTrue();
    }

    [Fact]
    public void EveryAllowedTool_IsAnnotatedReadOnly_ExceptTheApply_AndNoOtherIs()
    {
        foreach (var tool in McpTools.All) AssistantToolAllowlist.Allows(tool).ShouldBe(McpToolAnnotations.Of(tool).ReadOnlyHint == true || tool.Name == McpTools.ApplyPlan, tool.Name);
    }
}
