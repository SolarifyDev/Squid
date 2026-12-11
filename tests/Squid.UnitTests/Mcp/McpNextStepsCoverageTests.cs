using System.Linq;
using System.Reflection;
using Squid.Api.Mcp;
using Squid.Core.Services.OctopusImport.Exceptions;
using Squid.Core.Services.Plans;
using Squid.Message.Enums.OctopusImport;
using Squid.Message.Models.Plans;

namespace Squid.UnitTests.Mcp;

/// <summary>
/// Every error kind Squid can answer and every plan issue code has its own next step, so an agent is never left with the generic status line:
/// the kinds are found, not listed, so a new exception kind or issue code without a row fails here.
/// </summary>
public class McpNextStepsCoverageTests
{
    public static TheoryData<string> Kinds()
    {
        var data = new TheoryData<string>();

        foreach (var kind in AllKinds()) data.Add(kind);

        return data;
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public void EveryErrorKindAndIssueCode_HasANextStep(string kind)
    {
        McpNextSteps.ForKind(kind).ShouldNotBeNullOrWhiteSpace($"{kind} has no row in McpNextSteps: add one line telling an agent what to do (consistent with the squid skill's errors.md)");
    }

    [Fact]
    public void TheKindsFound_IncludeEachSource()
    {
        var kinds = AllKinds();

        kinds.ShouldContain(PlanIssueCodes.SecretSlotUnavailable, "plan issue codes");
        kinds.ShouldContain("UploadTicketExpired", "exceptions that declare an ErrorKind");
        kinds.ShouldContain(OctopusImportErrorKinds.StagingLost, "Octopus import kinds");
        kinds.ShouldContain(nameof(OctopusRestErrorKind.Tls), "Octopus REST kinds");
    }

    [Fact]
    public void APlanWithBlockers_SaysWhatToDoAboutEachKindOnce()
    {
        var plan = new PlanDto { Operations = [Blocked(PlanIssueCodes.ValidationFailed, PlanIssueCodes.ValidationFailed), Blocked(PlanIssueCodes.EnvironmentNotFound)] };

        var nextStep = McpNextSteps.ForPlan(plan);

        nextStep.ShouldStartWith("Nothing changed. The plan has blockers");
        nextStep.ShouldContain($"{PlanIssueCodes.ValidationFailed}: {McpNextSteps.ForKind(PlanIssueCodes.ValidationFailed)}");
        nextStep.ShouldContain($"{PlanIssueCodes.EnvironmentNotFound}: {McpNextSteps.ForKind(PlanIssueCodes.EnvironmentNotFound)}");
        nextStep.Split($"{PlanIssueCodes.ValidationFailed}:").Length.ShouldBe(2, "each kind once");
    }

    [Fact]
    public void ThePlanToolDescriptions_SayHowToReferAnEarlierResult()
    {
        var preview = McpTools.Find(McpTools.PreviewPlan).Usage;

        preview.ShouldContain($"{{\"{PlanReferences.RefProperty}\": \"<its ref>\", \"{PlanReferences.PathProperty}\": \"<JSON pointer>\"}}");
        preview.ShouldContain("dataSchema");
        McpTools.Find(McpTools.DescribeOperation).Usage.ShouldContain("dataSchema");
    }

    private static PlanOperationPreviewDto Blocked(params string[] codes) => new() { Blockers = codes.Select(c => new PlanIssueDto { Code = c }).ToList() };

    private static IReadOnlySet<string> AllKinds()
    {
        var assemblies = new[] { typeof(PlanIssueCodes).Assembly, typeof(McpNextSteps).Assembly };
        var declared = assemblies.SelectMany(a => a.GetTypes()).Where(t => typeof(Exception).IsAssignableFrom(t)).Select(t => t.GetField("ErrorKind", BindingFlags.Public | BindingFlags.Static)).Where(f => f is { IsLiteral: true }).Select(f => (string)f.GetRawConstantValue());

        return Constants(typeof(PlanIssueCodes)).Concat(declared).Concat(Constants(typeof(OctopusImportErrorKinds))).Concat(Enum.GetNames<OctopusRestErrorKind>()).ToHashSet(StringComparer.Ordinal);
    }

    private static IEnumerable<string> Constants(Type type) => type.GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral && f.FieldType == typeof(string)).Select(f => (string)f.GetRawConstantValue());
}
