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
    public void TheSummary_NamesThePlan_EachOperation_ItsTargetsAndChanges_ButNeverASecret()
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
                    Diff = new PlanDiffDto { Available = true, Changes = [new PlanFieldChangeDto { Path = "/password", IsSecret = true }, new PlanFieldChangeDto { Path = "/name", Current = JsonSerializer.SerializeToElement("a"), Requested = JsonSerializer.SerializeToElement("b") }] }
                }
            ]
        });

        summary.ShouldStartWith("Plan plan-9 (High risk, expires 2026-12-04 10:00:00 UTC) will:");
        summary.ShouldContain("1. Save the variables. (Variable_SaveVariables, Medium risk)");
        summary.ShouldContain("touches protected environment Production (#3)");
        summary.ShouldContain("names Environment #3");
        summary.ShouldContain("/password: set (secret, not shown)");
        summary.ShouldContain("/name: \"a\" -> \"b\"");
    }
}
