using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.ActionTypes;
using static Squid.Core.Services.DeploymentExecution.Handlers.ActionPropertySpecs;
using static Squid.Core.Services.DeploymentExecution.OpenClaw.OpenClawActionTypeSpecs;

namespace Squid.Core.Services.DeploymentExecution.OpenClaw;

/// <summary>Spec of <see cref="OpenClawFetchResultActionHandler"/>.</summary>
public sealed class OpenClawFetchResultActionTypeDescriptor : IActionTypeDescriptor
{
    public static readonly ActionTypeSpec Definition = OpenClawSpec(
        SpecialVariables.ActionTypes.OpenClawFetchResult,
        "Fetch OpenClaw Result",
        "Copy values from a JSON result into output variables.",
        [
            SourceVariable,
            JsonKey(SpecialVariables.OpenClaw.PropFieldMappings, "List mappings as JSON: [{\"JsonPath\":\"...\",\"OutputName\":\"...\"}].").WithSchema(PropertySchemas.ArrayOf(PropertySchemas.FromModel(typeof(FieldMapping), OpenClawExecutionStrategy.ModelJson))),
            TimeoutSeconds
        ],
        new Dictionary<string, string> { [SpecialVariables.OpenClaw.PropFieldMappings] = "[{\"JsonPath\":\"result.id\",\"OutputName\":\"RunId\"}]" });

    public ActionTypeSpec Spec => Definition;
}
