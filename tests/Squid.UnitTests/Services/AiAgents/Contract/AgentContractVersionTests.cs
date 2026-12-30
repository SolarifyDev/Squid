using System.Linq;
using Squid.Api.Mcp;
using Squid.Message.Models.AiAgents;

namespace Squid.UnitTests.Services.AiAgents.Contract;

/// <summary>
/// Skills check <c>agentContractVersion</c> before they use a tool, so each version's additions are pinned: every MCP tool is in exactly one
/// version, the newest version is the one the server reports, and a shipped version never changes.
/// </summary>
public class AgentContractVersionTests
{
    [Fact]
    public void TheCurrentVersion_IsTheNewestInTheChangelog()
    {
        AgentContextDto.CurrentContractVersion.ShouldBe(9);
        AgentContextDto.ContractChanges.Keys.Max().ShouldBe(AgentContextDto.CurrentContractVersion);
        AgentContextDto.ContractChanges.Keys.Order().ShouldBe(Enumerable.Range(1, AgentContextDto.CurrentContractVersion));
    }

    [Fact]
    public void EveryMcpTool_IsAddedByExactlyOneVersion()
    {
        var added = AgentContextDto.ContractChanges.Values.SelectMany(v => v).Where(e => e.StartsWith("squid_", StringComparison.Ordinal)).ToList();

        McpTools.All.Select(t => t.Name).ShouldBe(added, ignoreOrder: true, "a new MCP tool goes into a new contract version (AgentContextDto.ContractChanges), and a removed one is a breaking change");
        added.Distinct().Count().ShouldBe(added.Count);
    }

    [Fact]
    public void Version1_Version2_AndVersion3_ArePinned()
    {
        AgentContextDto.ContractChanges[1].ShouldBe(["squid_get_context", "squid_search_operations", "squid_describe_operation", "squid_call_read", "squid_preview_plan", "squid_apply_plan", "squid_list_projects", "squid_list_environments", "squid_list_targets", "squid_get_task", "squid_get_task_log", "squid_plan_create_project", "squid_plan_create_release", "squid_plan_deploy"]);
        AgentContextDto.ContractChanges[2].Where(e => e.StartsWith("squid_", StringComparison.Ordinal)).ShouldBe(["squid_prepare_package_upload", "squid_wait_task", "squid_list_step_types", "squid_describe_step_type", "squid_recommend_recipes", "squid_plan_publish"]);
        AgentContextDto.ContractChanges[2].Count(e => !e.StartsWith("squid_", StringComparison.Ordinal)).ShouldBe(4, "secret slots, commonProperties, field paths and the upload page");
        AgentContextDto.ContractChanges[3].Count(e => e.StartsWith("releases from a projectId alone", StringComparison.Ordinal)).ShouldBe(1, "server-resolved releases");
        AgentContextDto.ContractChanges[3].Where(e => e.StartsWith("squid_", StringComparison.Ordinal)).ShouldBe(["squid_plan_enroll_target", "squid_describe_resource_type", "squid_wait_upload", "squid_list_interruptions"]);
        AgentContextDto.ContractChanges[3].ShouldContain(e => e.StartsWith("steps on squid_wait_task", StringComparison.Ordinal));
        AgentContextDto.ContractChanges[3].ShouldContain(e => e.StartsWith("promptedVariables on a deployment preview", StringComparison.Ordinal));
        AgentContextDto.ContractChanges[3].ShouldContain(e => e.StartsWith("instructions, options and responsibleTeams", StringComparison.Ordinal));
    }

    [Fact]
    public void Version4_AddsTheReleaseList_AndTheVersionACallerNamesOnADeployment()
    {
        AgentContextDto.ContractChanges[4].Where(e => e.StartsWith("squid_", StringComparison.Ordinal)).ShouldBe(["squid_list_releases"]);
        AgentContextDto.ContractChanges[4].ShouldContain(e => e.StartsWith("releaseVersion on squid_plan_deploy", StringComparison.Ordinal));
    }

    [Fact]
    public void Version5_AddsTheWaitsForLongWork()
    {
        AgentContextDto.ContractChanges[5].Where(e => e.StartsWith("squid_", StringComparison.Ordinal)).ShouldBe(["squid_wait_upgrade", "squid_wait_import"]);
        AgentContextDto.ContractChanges[5].ShouldContain(e => e.StartsWith("previousStartedAt on an upgrade", StringComparison.Ordinal));
    }

    [Fact]
    public void Version6_AddsTheUploadToAnApp()
    {
        AgentContextDto.ContractChanges[6].ShouldBe(["squid_prepare_app_upload"]);
    }

    [Fact]
    public void Version7_AddsTheTriggerListAndCreationPreview()
    {
        AgentContextDto.ContractChanges[7].ShouldBe(["squid_list_triggers", "squid_plan_create_trigger"]);
    }

    [Fact]
    public void Version8_AddsGitRepositoryTriggers()
    {
        AgentContextDto.ContractChanges[8].ShouldBe(["Git repository discovery with ProjectTrigger_GetGitTriggerSources and GitRepository triggers on squid_plan_create_trigger"]);
    }

    [Fact]
    public void Version9_AddsProjectTriggerTypeCatalogsAndPreviews()
    {
        AgentContextDto.ContractChanges[9].Where(e => e.StartsWith("squid_", StringComparison.Ordinal)).ShouldBe(["squid_list_project_trigger_types", "squid_describe_project_trigger_type"]);
        AgentContextDto.ContractChanges[9].ShouldContain(e => e.Contains("project triggers", StringComparison.Ordinal));
    }

    [Fact]
    public void Version3_AddsTheShellLessUpload()
    {
        AgentContextDto.ContractChanges[3].Where(e => e.StartsWith("squid_", StringComparison.Ordinal)).ShouldContain("squid_wait_upload");
        AgentContextDto.ContractChanges[3].ShouldContain(e => e.Contains("mode \"page\"", StringComparison.Ordinal));
        AgentContextDto.ContractChanges[3].ShouldContain(e => e.Contains("ticketId", StringComparison.Ordinal));
    }

    [Fact]
    public void Version3_MasksSecretsForAgents()
    {
        AgentContextDto.ContractChanges[3].Count(e => e.StartsWith("secrets masked in every answer to an AI agent", StringComparison.Ordinal)).ShouldBe(1, "answers masked for agents");
    }
}
