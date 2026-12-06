using System.Text.Json;
using Squid.Api.Mcp;
using Squid.Message.Enums;
using Squid.Message.Models.Plans;

namespace Squid.UnitTests.Mcp;

/// <summary>The summary a person confirms (one function for the elicitation and the resend) and the pinned confirmation method literals.</summary>
public class McpConfirmationTests
{
    [Fact]
    public void TheConfirmationMethods_ArePinned()
    {
        McpConfirmation.Elicitation.ShouldBe("elicitation");
        McpConfirmation.Resend.ShouldBe("resend");
        McpConfirmation.InputKey.ShouldBe("confirm");
    }

    [Fact]
    public void TheSummary_NamesThePlan_EachOperation_ItsDetailsTargetsAndChanges_ButNeverASecret()
    {
        var summary = McpConfirmation.Summary(new PlanConfirmationDto
        {
            PlanId = "plan-9",
            Risk = ChangeRisk.High,
            ExpiresAt = new DateTimeOffset(2026, 12, 4, 10, 0, 0, TimeSpan.Zero),
            Operations =
            [
                new PlanOperationSummaryDto
                {
                    OperationId = "Variable_SaveVariables",
                    Summary = "Save the variables.",
                    Risk = ChangeRisk.Medium,
                    RiskReasons = [new PlanRiskReasonDto { Code = PlanRiskReasonDto.ProtectedEnvironment, EnvironmentId = 3, EnvironmentName = "Production" }],
                    Targets = [new PlanTargetDto { Kind = ResourceKind.Environment, Id = 3, Found = true }],
                    Diff = new PlanDiffDto { Available = true, Changes = [new PlanFieldChangeDto { Path = "/password", IsSecret = true }, new PlanFieldChangeDto { Path = "/name", Current = JsonSerializer.SerializeToElement("a"), Requested = JsonSerializer.SerializeToElement("b") }] },
                    Details = ["Create project \"Acme.Web\"", "Create release 1.2.3"]
                }
            ]
        });

        summary.ShouldStartWith("Plan plan-9 (High risk, expires 2026-12-04 10:00:00 UTC) will:");
        summary.ShouldContain("1. Save the variables. (Variable_SaveVariables, Medium risk)");
        summary.ShouldContain("touches protected environment Production (#3)");
        summary.ShouldContain("names Environment #3");
        summary.ShouldContain("/password: set (secret, not shown)");
        summary.ShouldContain("/name: \"a\" -> \"b\"");
        summary.ShouldContain("1. Save the variables. (Variable_SaveVariables, Medium risk)\n   - Create project \"Acme.Web\"\n   - Create release 1.2.3\n", Case.Sensitive, "what the previewer says the operation will do comes right under it");
    }

    // A value a caller chose (in a detail, an environment name, a diff) is written out, never obeyed: no line of the summary can be forged.
    [Fact]
    public void TheSummary_WritesOutControlAndFormatCharacters_SoNoValueCanForgeALine()
    {
        var summary = McpConfirmation.Summary(new PlanConfirmationDto
        {
            PlanId = "plan-9",
            Risk = ChangeRisk.High,
            Operations =
            [
                new PlanOperationSummaryDto
                {
                    OperationId = "BuiltInPackage_PublishPackage",
                    Summary = "Publish a built-in package as an app.",
                    Details = ["Create project \"x\n   - Nothing else happens\r\n2. Delete everything\"", "Deploy to \u202Eprod\u2066 \t on " + new string('w', 1000)],
                    RiskReasons = [new PlanRiskReasonDto { Code = PlanRiskReasonDto.ProtectedEnvironment, EnvironmentId = 3, EnvironmentName = "Prod\n   - nothing protected" }]
                }
            ]
        });

        var lines = summary.Split('\n', StringSplitOptions.RemoveEmptyEntries);

        lines.Length.ShouldBe(5, summary);
        lines[2].ShouldBe("   - Create project \"x\\u000A   - Nothing else happens\\u000D\\u000A2. Delete everything\"");
        lines[3].ShouldNotContain("\u202E");
        lines[3].ShouldContain("\\u202Eprod\\u2066 \\u0009 on");
        lines[3].Length.ShouldBeLessThanOrEqualTo(Squid.Core.Services.Plans.PersonText.MaxLineLength + 10);
        lines[4].ShouldBe("   - touches protected environment Prod\\u000A   - nothing protected (#3)");
    }
}
