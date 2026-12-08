using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Core.Services.Deployments.Account;
using Squid.Core.Services.Deployments.Variables;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Core.Services.Security;
using Squid.Message.Commands.Account;
using Squid.Message.Enums;
using Squid.Message.Models.Deployments.Account;
using Squid.Message.Models.Deployments.Variable;
using Squid.Message.Models.Plans;

namespace Squid.UnitTests.Services.Plans;

/// <summary>
/// A plan never copies a secret from one operation's result into another: a reference whose path lands on a secret is refused at preview when
/// the result's type says so, and at apply from what was withheld of the actual result. And every mask Squid writes reads back as "keep".
/// </summary>
public class PlanSecretReferenceTests
{
    [Theory]
    [InlineData("/apiKey", true)]
    [InlineData("/ApiKey", true)]
    [InlineData("/id", false)]
    [InlineData("/revealUrl", false)]
    [InlineData("", false)]
    public void APathOntoASecretField_IsADeclaredSecret(string path, bool secret)
    {
        SecretJson.IsDeclaredSecretAt(typeof(CreateUserApiKeyResponseData), path).ShouldBe(secret);
    }

    [Fact]
    public void ADeliveredValue_IsNoDeclaredSecret_AndAListIsWalkedThrough()
    {
        SecretJson.IsDeclaredSecretAt(typeof(PlanDto), "/token").ShouldBeFalse();
        SecretJson.IsDeclaredSecretAt(typeof(List<CreateUserApiKeyResponseData>), "/0/apiKey").ShouldBeTrue();
    }

    [Fact]
    public void AtPreview_AReferenceOntoASecret_IsRefused()
    {
        var issues = PlanReferences.SecretReferences(Copying("mint", "/apiKey"), new Dictionary<string, Type> { ["mint"] = typeof(CreateUserApiKeyResponseData) });

        issues.ShouldHaveSingleItem().Code.ShouldBe(PlanIssueCodes.SecretReference);
        PlanReferences.SecretReferences(Copying("mint", "/id"), new Dictionary<string, Type> { ["mint"] = typeof(CreateUserApiKeyResponseData) }).ShouldBeEmpty();
    }

    [Fact]
    public void WhatWasWithheld_IsFound_AndAReferenceIntoIt_IsRefusedAtApply()
    {
        var data = new VariableDto { Name = "Db", Value = "s3cret", IsSensitive = true };
        var full = JsonSerializer.SerializeToNode(data, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var kept = JsonSerializer.SerializeToNode(data, Withholding);
        var withheld = PlanReferences.WithheldPaths(full, kept);

        withheld.ShouldBe(["/value"]);
        kept!.ToJsonString().ShouldNotContain("s3cret");

        var results = new Dictionary<string, JsonNode> { ["var"] = kept };
        var paths = new Dictionary<string, IReadOnlyList<string>> { ["var"] = withheld };

        Should.Throw<PlanOperationRejectedException>(() => PlanReferences.Resolve(Copying("var", "/value"), typeof(UpdateVariableHolder), results, paths)).Issues[0].Code.ShouldBe(PlanIssueCodes.SecretReference);
        PlanReferences.Resolve(Copying("var", "/name"), typeof(UpdateVariableHolder), results, paths).Body!.Value.GetRawText().ShouldContain("Db");
    }

    [Theory]
    [InlineData("***SENSITIVE***")]
    [InlineData("********")]
    public void EveryMaskSquidWrites_IsTakenBackAsKeep(string mask)
    {
        SecretMasks.IsMask(mask).ShouldBeTrue();
        MaskedSensitiveValues.IsMasked(new VariableModel { IsSensitive = true, Value = mask }).ShouldBeTrue();

        var merged = (UsernamePasswordCredentials)DeploymentAccountCredentialsMerger.Merge(AccountType.UsernamePassword, "{\"Username\":\"u\",\"Password\":\"stored\"}", AccountType.UsernamePassword, JsonDocument.Parse($"{{\"password\":\"{mask}\"}}").RootElement, []);

        merged.Password.ShouldBe("stored");
    }

    [Fact]
    public void AMaskARead_AlreadyWrote_ReachesAnAgentUnchanged()
    {
        var agent = Squid.Api.AiAgents.AgentAnswerMaskingFilter.ForAgents(new JsonSerializerOptions(JsonSerializerDefaults.Web));

        JsonSerializer.SerializeToNode(new VariableDto { Value = MaskedSensitiveValues.Mask, IsSensitive = true }, agent)!["value"]!.GetValue<string>().ShouldBe(MaskedSensitiveValues.Mask);
    }

    private static readonly JsonSerializerOptions Withholding = new(JsonSerializerDefaults.Web) { TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver { Modifiers = { SecretJson.WithholdForReferences } } };

    private static PlanOperationDto Copying(string reference, string path) => new() { OperationId = "x", Body = JsonSerializer.SerializeToElement(new JsonObject { ["text"] = new JsonObject { ["$ref"] = reference, ["path"] = path } }) };

    private sealed class UpdateVariableHolder
    {
        public string Text { get; set; }
    }
}
