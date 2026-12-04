using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using ModelContextProtocol.AspNetCore;
using Squid.Api.Mcp;
using Squid.Core.Services.AiAgents;
using Squid.Core.Settings.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Squid.Message.Enums.AiAgents;

namespace Squid.UnitTests.Mcp;

/// <summary>
/// The pinned surface of the MCP endpoint: its path, stateless mode, settings defaults and tool names (installed plugins and skills depend on
/// every one of them), and the facts each tool derives rather than declares: annotations from the kind of call it sends, its input schema from
/// its canonical operation.
/// </summary>
public class McpToolTableTests
{
    private readonly McpTestHost _host = new();

    [Fact]
    public void ThePath_IsPinned() => McpEndpoint.Path.ShouldBe("/mcp");

    [Fact]
    public void TheTransport_IsStateless_SetExplicitly()
    {
        var options = new HttpServerTransportOptions { SessionMode = HttpServerSessionMode.Stateful };

        McpEndpoint.ConfigureTransport(options);

        options.SessionMode.ShouldBe(HttpServerSessionMode.Stateless);
    }

    [Fact]
    public void TheSettings_HaveTheirCodeDefaults()
    {
        var setting = new McpSetting();

        setting.MaxResultChars.ShouldBe(60_000);
        setting.SearchLimit.ShouldBe(20);
        setting.LogTailLines.ShouldBe(200);
    }

    [Fact]
    public void TheToolNames_ArePinned()
    {
        McpTools.All.Select(t => t.Name).ShouldBe(["squid_get_context", "squid_search_operations", "squid_describe_operation", "squid_call_read", "squid_list_projects", "squid_list_environments", "squid_list_targets", "squid_get_task", "squid_get_task_log"]);
    }

    [Fact]
    public void TheToolNames_AreUniqueAndPrefixed()
    {
        McpTools.All.Select(t => t.Name).Distinct().Count().ShouldBe(McpTools.All.Count);
        McpTools.All.ShouldAllBe(t => Regex.IsMatch(t.Name, "^squid_[a-z_]{1,40}$"));
        McpTools.All.ShouldAllBe(t => !string.IsNullOrWhiteSpace(t.Title));
    }

    [Fact]
    public void EveryToolSendingOneMessage_SendsARead()
    {
        McpTools.All.Where(t => !t.NamesOperation).ShouldAllBe(t => AgentRiskPolicy.KindWhenSent(t.MessageType) == AgentCallKind.Read);
    }

    [Fact]
    public void EveryToolsAnnotations_AreDerivedFromTheKindItSends_AllFourSet()
    {
        foreach (var tool in _host.Catalog.Tools)
        {
            var annotations = tool.ProtocolTool.Annotations;
            var reads = tool.Definition.Kind == AgentCallKind.Read;

            annotations.ShouldNotBeNull(tool.Definition.Name);
            annotations.Title.ShouldBe(tool.Definition.Title);
            annotations.ReadOnlyHint.ShouldBe(reads, tool.Definition.Name);
            annotations.DestructiveHint.ShouldBe(!reads, tool.Definition.Name);
            annotations.IdempotentHint.ShouldBe(true, tool.Definition.Name);
            annotations.OpenWorldHint.ShouldBe(!reads, tool.Definition.Name);
        }
    }

    [Fact]
    public void ATool_ThatWouldSendAChange_CannotBeAnnotatedYet()
    {
        var change = new McpToolDefinition("squid_change", "Change", "", typeof(Squid.Message.Commands.Deployments.Environment.UpdateEnvironmentCommand));

        Should.Throw<InvalidOperationException>(() => McpToolAnnotations.Of(change));
    }

    [Fact]
    public void ACuratedTool_TakesItsOperationsRouteValuesInputAndSpace()
    {
        var log = Schema(McpTools.GetTaskLog);

        log["type"]!.GetValue<string>().ShouldBe("object");
        log["required"]!.AsArray().Select(r => r!.GetValue<string>()).ShouldContain("taskId");
        log["properties"]!["afterSequenceNumber"].ShouldNotBeNull();
        log["properties"]!["take"]!["default"]!.GetValue<int>().ShouldBe(200);
        log["properties"]!["spaceId"].ShouldBeNull("a task is not space-scoped");

        var projects = Schema(McpTools.ListProjects);

        projects["properties"]!["spaceId"]!["type"]!.GetValue<string>().ShouldBe("integer");
        projects["properties"]!["keyword"].ShouldNotBeNull();
        projects.ToJsonString().ShouldNotContain("$ref");
    }

    [Fact]
    public void TheSearchTool_DefaultsToTheSearchLimit()
    {
        var host = new McpTestHost(new McpSetting { SearchLimit = 7 });

        JsonNodeOf(host, McpTools.SearchOperations)["properties"]!["take"]!["default"]!.GetValue<int>().ShouldBe(7);
    }

    [Fact]
    public void CallRead_HasTheFixedNamedOperationShape()
    {
        var schema = Schema(McpTools.CallRead);

        schema["properties"]!.AsObject().Select(p => p.Key).ShouldBe(["operationId", "routeValues", "query", "spaceId"]);
        schema["required"]!.AsArray().Select(r => r!.GetValue<string>()).ShouldBe(["operationId"]);
    }

    [Fact]
    public void EveryToolDescription_StartsWithItsMessagesSummary()
    {
        _host.Catalog.Find(McpTools.ListProjects).ProtocolTool.Description.ShouldStartWith("List the projects of the current space.");
        _host.Catalog.Find(McpTools.GetTaskLog).ProtocolTool.Description.ShouldContain("untrusted");
    }

    [Fact]
    public void ARow_ThatNoCanonicalOperationBinds_DoesNotResolve()
    {
        var host = new McpTestHost(definitions: [Unbound]);

        Should.Throw<InvalidOperationException>(() => host.Catalog.Tools).Message.ShouldContain("GetProjectRequest");
    }

    // The tools resolve while the endpoint is mapped, at startup: a broken row stops the host instead of failing every call.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MappingTheEndpoint_ResolvesEveryTool(bool broken)
    {
        var builder = Microsoft.AspNetCore.Builder.WebApplication.CreateBuilder();

        builder.Services.AddRouting();
        builder.Services.AddSquidMcp();
        builder.Services.AddSingleton((broken ? new McpTestHost(definitions: [Unbound]) : _host).Catalog);

        using var app = builder.Build();

        if (broken) Should.Throw<InvalidOperationException>(() => app.MapSquidMcp());
        else Should.NotThrow(() => app.MapSquidMcp());
    }

    private static readonly McpToolDefinition Unbound = McpToolDefinition.Sends<Squid.Message.Requests.Deployments.Project.GetProjectRequest>("squid_unbound", "Unbound", "");

    private System.Text.Json.Nodes.JsonNode Schema(string tool) => JsonNodeOf(_host, tool);

    private static System.Text.Json.Nodes.JsonNode JsonNodeOf(McpTestHost host, string tool) => System.Text.Json.Nodes.JsonNode.Parse(host.Catalog.Find(tool).ProtocolTool.InputSchema.GetRawText())!;
}
