using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization.Metadata;
using Squid.Api.AiAgents;
using Squid.Core.Services.Security;
using Squid.Message.Attributes;
using Squid.Message.Commands.Account;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Variable;
using Squid.Message.Models.Plans;

namespace Squid.UnitTests.Services.Security;

/// <summary>
/// <see cref="SecretJson.MaskForAgents"/>, the one rule every answer to an AI agent is written with (REST through <see cref="AgentAnswerMaskingFilter"/>,
/// MCP through <c>McpJson</c>): each secret masked by its marker, a value the caller must act on delivered as it is, reading unchanged, and the
/// API's own options (what everyone else gets) untouched.
/// </summary>
public class AgentAnswerMaskingTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static readonly JsonSerializerOptions Agent = AgentAnswerMaskingFilter.ForAgents(Web);

    [Fact]
    public void ASecretField_ReadsAsTheMask_ForAnAgent_AndAsItIs_ForAnyoneElse()
    {
        var key = new CreateUserApiKeyResponseData { Id = 7, ApiKey = "squid-raw-key" };

        Write(key, Agent)["apiKey"]!.GetValue<string>().ShouldBe(EndpointSecretFields.MaskedValue);
        Write(key, Agent)["id"]!.GetValue<int>().ShouldBe(7);
        Write(key, Web)["apiKey"]!.GetValue<string>().ShouldBe("squid-raw-key");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void AnEmptySecret_StaysEmpty_SoIsSetStaysObservable(string value)
    {
        var written = Write(new CreateUserApiKeyResponseData { ApiKey = value }, Agent)["apiKey"];

        (written?.GetValue<string>()).ShouldBe(value);
    }

    [Fact]
    public void AValueDeliveredToTheCaller_IsWrittenAsItIs_ForAnAgentToo()
    {
        Write(new PlanDto { Token = "plan-token" }, Agent)["token"]!.GetValue<string>().ShouldBe("plan-token");
    }

    [Fact]
    public void ASecretThatIsNotText_IsLeftOut_ForAnAgent()
    {
        var json = JsonSerializer.Serialize(new Holder { Secrets = new() { ["k"] = "map-secret" }, Credentials = JsonDocument.Parse("{\"password\":\"blob-secret\"}").RootElement, Shown = "shown" }, Agent);

        json.ShouldNotContain("map-secret");
        json.ShouldNotContain("blob-secret");
        json.ShouldNotContain("secrets");
        json.ShouldContain("shown");
    }

    [Theory]
    [InlineData(true, "********")]
    [InlineData(false, "plain")]
    public void ASecretWhenValue_IsMasked_OnlyWhereItsFlagIsSet(bool sensitive, string expected)
    {
        Write(new VariableDto { Name = "Db", Value = "plain", IsSensitive = sensitive }, Agent)["value"]!.GetValue<string>().ShouldBe(expected);
    }

    [Fact]
    public void AStepPropertysRawSecret_IsMasked_WhileOneThatHoldsNoSecret_ReadsAsItIs()
    {
        var key = SecretActionProperties.Keys.First();

        Value(new DeploymentActionPropertyDto { PropertyName = key, PropertyValue = "raw-pfx" }).ShouldBe(EndpointSecretFields.MaskedValue);
        Value(new DeploymentActionPropertyDto { PropertyName = key, PropertyValue = "#{Certificate}" }).ShouldBe("#{Certificate}");
        Value(new DeploymentActionPropertyDto { PropertyName = key, PropertyValue = "{\"TOKEN\":\"********\"}" }).ShouldBe("{\"TOKEN\":\"********\"}", "a masked map keeps its names");
        Value(new DeploymentActionPropertyDto { PropertyName = "Squid.Action.Script.ScriptBody", PropertyValue = "echo hi" }).ShouldBe("echo hi");
    }

    [Fact]
    public void AnObjectProperty_IsMaskedAsItsOwnType_AsAnAppliedPlansOperationData()
    {
        var applied = new ApplyPlanResultDto { Operations = [new PlanOperationResultDto { Data = new CreateUserApiKeyResponseData { ApiKey = "minted-raw-key", RevealUrl = "/secrets/abc" } }] };

        var json = JsonSerializer.Serialize(applied, Agent);

        json.ShouldNotContain("minted-raw-key");
        json.ShouldContain("/secrets/abc");
    }

    [Fact]
    public void Reading_IsUnchanged()
    {
        var read = JsonSerializer.Deserialize<CreateUserApiKeyResponseData>("{\"apiKey\":\"incoming\"}", Agent);

        read!.ApiKey.ShouldBe("incoming");
    }

    [Fact]
    public void TheApisOwnOptions_AreNotChanged()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        AgentAnswerMaskingFilter.ForAgents(options);

        JsonSerializer.Serialize(new CreateUserApiKeyResponseData { ApiKey = "still-raw" }, options).ShouldContain("still-raw");
    }

    private static string Value(DeploymentActionPropertyDto property) => Write(property, Agent)["propertyValue"]!.GetValue<string>();

    private static JsonNode Write<T>(T value, JsonSerializerOptions options) => JsonSerializer.SerializeToNode(value, options)!;

    private sealed class Holder
    {
        [SecretField] public Dictionary<string, string> Secrets { get; set; }

        [SecretField] public JsonElement? Credentials { get; set; }

        public string Shown { get; set; }
    }
}
