using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentValidation;
using FluentValidation.Results;
using Squid.Api.Errors;
using Squid.Api.Mcp;
using Squid.Message.Models.Plans;
using Squid.Message.Response;

namespace Squid.UnitTests.Mcp;

/// <summary>
/// Over MCP, every field error, plan issue and warning also names its field as the JSON pointer an agent writes (camelCase, indexes as segments);
/// REST JSON, which the UI reads, has no <c>path</c>.
/// </summary>
public class McpFieldPathsTests
{
    [Theory]
    [InlineData("Step.Actions[0].Properties[2].PropertyName", "/step/actions/0/properties/2/propertyName")]
    [InlineData("Step.Actions[1].ActionType", "/step/actions/1/actionType")]
    [InlineData("Step.Actions[0].Properties", "/step/actions/0/properties")]
    [InlineData("ProcessId", "/processId")]
    [InlineData("Variables[0].Scopes[3].ScopeValue", "/variables/0/scopes/3/scopeValue")]
    [InlineData("Values[\"a/b\"]", "/values/a~1b")]
    [InlineData("/body/step/name", "/body/step/name")]
    [InlineData("", "")]
    [InlineData(null, null)]
    public void AField_IsItsJsonPointer(string field, string path)
    {
        McpFieldPaths.Of(field).ShouldBe(path);
    }

    [Fact]
    public void AToolsFailure_CarriesThePath_NextToEachFieldError()
    {
        var result = McpToolResults.Error(new ValidationException([new ValidationFailure("Step.Actions[0].Properties[2].PropertyName", "unknown key")]));
        var error = JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!["fieldErrors"]![0]!;

        error["field"]!.GetValue<string>().ShouldBe("Step.Actions[0].Properties[2].PropertyName");
        error["path"]!.GetValue<string>().ShouldBe("/step/actions/0/properties/2/propertyName");
    }

    [Fact]
    public void APlansBlockers_AndAWarning_CarryThePath_AndAnIssueWithoutAFieldHasNone()
    {
        var plan = new PlanDto { Operations = [new PlanOperationPreviewDto { Blockers = [new PlanIssueDto { Code = "ValidationFailed", Field = "Step.Name" }, new PlanIssueDto { Code = "Rejected" }] }] };
        var json = JsonSerializer.SerializeToNode(plan, McpJson.Options)!;
        var warning = JsonSerializer.SerializeToNode(new SquidWarning("Step.Actions[0].Properties[1].PropertyName", "Squid.Action.X", "unknown"), McpJson.Options)!;

        json["operations"]![0]!["blockers"]![0]!["path"]!.GetValue<string>().ShouldBe("/step/name");
        json["operations"]![0]!["blockers"]![1]!.AsObject().ContainsKey("path").ShouldBeFalse();
        warning["path"]!.GetValue<string>().ShouldBe("/step/actions/0/properties/1/propertyName");
    }

    // The UI reads `field` from REST answers, written with the web defaults: nothing is added there.
    [Fact]
    public void RestJson_HasNoPath()
    {
        var envelope = SquidErrorResponses.From(new ValidationException([new ValidationFailure("Step.Name", "empty")]));
        var rest = JsonSerializer.SerializeToNode(envelope, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        envelope.Code.ShouldBe(HttpStatusCode.BadRequest);
        rest["fieldErrors"]![0]!.AsObject().Select(p => p.Key).ShouldBe(["field", "message"]);
        JsonSerializer.SerializeToNode(new PlanIssueDto { Field = "Step.Name" }, new JsonSerializerOptions(JsonSerializerDefaults.Web))!.AsObject().ContainsKey("path").ShouldBeFalse();
    }

    // Arguments are read with the same options: a path in them is ignored, not bound.
    [Fact]
    public void ReadingWithTheMcpOptions_IgnoresAPath()
    {
        var issue = JsonSerializer.Deserialize<PlanIssueDto>("{\"field\":\"Step.Name\",\"path\":\"/x\"}", McpJson.Options)!;

        issue.Field.ShouldBe("Step.Name");
    }
}
