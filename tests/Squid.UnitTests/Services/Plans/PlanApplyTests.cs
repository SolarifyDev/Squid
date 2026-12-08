using System.Linq;
using System.Text.Json;
using FluentValidation;
using Squid.Core.Services.Idempotency;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Core.Settings.Idempotency;
using Squid.Core.Settings.Plans;
using Squid.Core.Validators.Plans;
using Squid.Message.Attributes;
using Squid.Message.Commands.Plans;
using Squid.Message.Enums.Events;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Plans;

namespace Squid.UnitTests.Services.Plans;

/// <summary>Pinned values and pure rules of applying a plan: error kinds, the per-operation key, the applied-token ledger, and what a stored result keeps.</summary>
public class PlanApplyTests
{
    [Fact]
    public void ErrorKinds_ArePinned()
    {
        // Clients branch on these: renaming one is a breaking change of the apply response.
        new[] { PlanTokenInvalidException.ErrorKind, PlanExpiredException.ErrorKind, PlanRequestMismatchException.ErrorKind, PlanDriftedException.ErrorKind, PlanConfirmationRequiredException.ErrorKind, PlanApplyInProgressException.ErrorKind }
            .ShouldBe(["PlanTokenInvalid", "PlanExpired", "PlanRequestMismatch", "PlanDrifted", "ConfirmationRequired", "PlanApplyInProgress"]);
    }

    [Fact]
    public void StatusValues_ArePinned()
    {
        ((int)PlanApplyStatus.Applied, (int)PlanApplyStatus.PartiallyApplied, (int)PlanApplyStatus.Failed, (int)PlanApplyStatus.Interrupted).ShouldBe((1, 2, 3, 4));
        ((int)PlanOperationStatus.Applied, (int)PlanOperationStatus.Failed, (int)PlanOperationStatus.NotRun).ShouldBe((1, 2, 3));
        ((short)EventCategory.AgentPlanApplied).ShouldBe((short)25);
    }

    [Fact]
    public void EachOperation_GetsAValidKeyOfItsOwn_DistinctPerPlanAndIndex()
    {
        var planId = "Zk3-_x9QmY2bWv1Lr8TnAg";

        var keys = new[] { PlanService.OperationIdempotencyKey(planId, 0), PlanService.OperationIdempotencyKey(planId, 1), PlanService.OperationIdempotencyKey("other", 0) };

        keys.ShouldAllBe(k => IdempotencyHeaders.IsValidKey(k));
        keys.Distinct().Count().ShouldBe(3);
        keys[0].ShouldBe("plan:Zk3-_x9QmY2bWv1Lr8TnAg:0");
    }

    [Fact]
    public void AppliedTokens_AreForgottenOnlyLongAfterTheyExpired()
    {
        // A taken token id is purged with the idempotency records; it must outlive every token that could still be applied.
        new IdempotencySetting().Retention.ShouldBeGreaterThan(new PlanSetting().TokenLifetime * 4);
        PostgresAppliedPlans.MessageType.ShouldBe("squid:plan-applied");
        PostgresAppliedPlans.MessageType.ShouldContain(':', customMessage: "no CLR type name holds ':', so the ledger never shares a row with a command's own key");
    }

    [Fact]
    public void AStoredResult_LeavesOutTheSecretFieldsOfAnOperationsData_TheLiveAnswerKeepsThem()
    {
        var result = new ApplyPlanResultDto { PlanId = "p", Status = PlanApplyStatus.Applied, Operations = [new PlanOperationResultDto { Ref = "key", Status = PlanOperationStatus.Applied, Data = new KeyData { Id = 7, ApiKey = "secret-value" } }] };

        var live = JsonSerializer.Serialize(result, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var stored = IdempotencyJson.SerializeResponse(result);

        live.ShouldContain("secret-value");
        stored.ShouldNotContain("secret-value");
        stored.ShouldContain("\"id\":7");
    }

    [Theory]
    [InlineData("sqp1.x", null, null, false)]
    [InlineData(null, null, null, true)]                        // no token
    [InlineData("sqp1.x", "plan-1", null, true)]                // confirmed, but not said how
    [InlineData("sqp1.x", "plan-1", "harness-prompt", false)]
    [InlineData("sqp1.x", null, "harness-prompt", false)]
    public void ApplyShape_IsValidated(string token, string confirmedPlanId, string method, bool refused)
    {
        var validate = () => new ApplyPlanCommandValidator().ValidateMessage(new ApplyPlanCommand { Token = token, ConfirmedPlanId = confirmedPlanId, ConfirmationMethod = method, Operations = [new PlanOperationDto { Ref = "a", OperationId = "X" }] });

        if (refused) validate.ShouldThrow<ValidationException>();
        else validate.ShouldNotThrow();
    }

    [Fact]
    public void ConfirmationMethod_IsLengthLimited()
    {
        var validate = () => new ApplyPlanCommandValidator().ValidateMessage(new ApplyPlanCommand { Token = "sqp1.x", ConfirmedPlanId = "p", ConfirmationMethod = new string('x', ApplyPlanCommand.MaxConfirmationMethodLength + 1), Operations = [new PlanOperationDto { Ref = "a", OperationId = "X" }] });

        validate.ShouldThrow<ValidationException>();
        ApplyPlanCommand.MaxConfirmationMethodLength.ShouldBe(64);
    }

    public sealed class KeyData
    {
        public int Id { get; set; }

        [SecretField]
        public string ApiKey { get; set; }
    }
}
