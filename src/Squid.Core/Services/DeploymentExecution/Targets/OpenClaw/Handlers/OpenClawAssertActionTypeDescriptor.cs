using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.ActionTypes;
using static Squid.Core.Services.DeploymentExecution.Handlers.ActionPropertySpecs;
using static Squid.Core.Services.DeploymentExecution.OpenClaw.OpenClawActionTypeSpecs;

namespace Squid.Core.Services.DeploymentExecution.OpenClaw;

/// <summary>Spec of <see cref="OpenClawAssertActionHandler"/>.</summary>
public sealed class OpenClawAssertActionTypeDescriptor : IActionTypeDescriptor
{
    public static readonly ActionTypeSpec Definition = OpenClawSpec(
        SpecialVariables.ActionTypes.OpenClawAssert,
        "Assert OpenClaw Result",
        "Fail the step unless a value in a JSON result matches the expectation.",
        [
            StringKey(SpecialVariables.OpenClaw.PropJsonPath, "Set the dot path of the value to check, for example result.status."),
            EnumKey(SpecialVariables.OpenClaw.PropOperator, "Choose how to compare; an unknown operator compares with equals.", "equals", Value("equals"), Value("equalsignorecase"), Value("contains"), Value("matches"), Value("notequals"), Value("greaterthan"), Value("lessthan")),
            StringKey(SpecialVariables.OpenClaw.PropExpected, "Set the expected value."),
            SourceVariable,
            TimeoutSeconds
        ],
        new Dictionary<string, string> { [SpecialVariables.OpenClaw.PropJsonPath] = "ok", [SpecialVariables.OpenClaw.PropExpected] = "true" });

    public ActionTypeSpec Spec => Definition;
}
