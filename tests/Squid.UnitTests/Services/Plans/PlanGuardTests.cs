using System.IO;
using System.Linq;
using System.Reflection;
using FluentValidation;
using FluentValidation.Results;
using Mediator.Net.Contracts;
using Microsoft.AspNetCore.Http;
using Squid.Core.Middlewares.SpaceScope;
using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Plans;
using Squid.Core.Settings.Plans;
using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Core.Validators.Plans;
using Squid.Message.Models.Plans;
using Squid.Message.Requests.Plans;

namespace Squid.UnitTests.Services.Plans;

/// <summary>Reflection guards and pinned values of plans: what a plan can name, how its blockers are coded, and its code-default lifetimes.</summary>
public class PlanGuardTests
{
    [Fact]
    public void EveryCommandWithAStreamOrFileBody_IsNotPlannable()
    {
        var streaming = typeof(ResourceKind).Assembly.GetTypes().Where(t => t.IsClass && !t.IsAbstract && typeof(ICommand).IsAssignableFrom(t) && t.GetProperties().Any(p => typeof(Stream).IsAssignableFrom(p.PropertyType) || typeof(IFormFile).IsAssignableFrom(p.PropertyType))).ToList();

        streaming.Count.ShouldBeGreaterThanOrEqualTo(2, "the scan must see the package push and the Octopus upload");
        streaming.Where(t => t.GetCustomAttribute<NotPlannableAttribute>() == null).Select(t => t.Name).ShouldBeEmpty("a plan hashes its request and sends it again at apply: a stream cannot be either, so mark the command [NotPlannable(\"...\")]");
    }

    [Fact]
    public void EveryResourceKind_HasAStateStamp()
    {
        var stamped = new ResourceStateStamps(null).Kinds;

        Enum.GetValues<ResourceKind>().Except(stamped).ShouldBeEmpty("a plan fingerprints every resource it names: add the kind's version column or LastModifiedDate to ResourceStateStamps");
    }

    [Fact]
    public void Lifetimes_ArePinned()
    {
        var setting = new PlanSetting();

        setting.TokenLifetime.ShouldBe(TimeSpan.FromMinutes(15));
        IResourceStateStamps.Absent.ShouldBe("absent");
    }

    [Fact]
    public void IssueCodes_ArePinned()
    {
        // Clients branch on these codes: renaming one is a breaking change of the plan response.
        new[] { PlanIssueCodes.PermissionDenied, PlanIssueCodes.CrossSpaceAccessDenied, PlanIssueCodes.HumanOnlyOperation, PlanIssueCodes.InteractiveSessionRequired, PlanIssueCodes.ValidationFailed, PlanIssueCodes.ReferencesOutsideSpace, PlanIssueCodes.NotFound, PlanIssueCodes.Conflict, PlanIssueCodes.Rejected, PlanIssueCodes.UnknownOperation, PlanIssueCodes.OperationNotPlannable, PlanIssueCodes.ReadsAreNotPlanned, PlanIssueCodes.InvalidBody, PlanIssueCodes.MissingRouteValue, PlanIssueCodes.SpaceMismatch, PlanIssueCodes.InvalidReference, PlanIssueCodes.UnresolvedReference }
            .ShouldBe(["PermissionDenied", "CrossSpaceAccessDenied", "HumanOnlyOperation", "InteractiveSessionRequired", "ValidationFailed", "ReferencesOutsideSpace", "NotFound", "Conflict", "Rejected", "UnknownOperation", "OperationNotPlannable", "ReadsAreNotPlanned", "InvalidBody", "MissingRouteValue", "SpaceMismatch", "InvalidReference", "UnresolvedReference"]);
    }

    [Fact]
    public void PipelineRefusals_BecomeBlockersUnderStableCodes()
    {
        Code(new PermissionDeniedException(Permission.EnvironmentEdit, "no role")).ShouldBe(("PermissionDenied", "EnvironmentEdit"));
        Code(new CrossSpaceAccessDeniedException(1, 2)).ShouldBe(("CrossSpaceAccessDenied", null));
        Code(new HumanOnlyOperationException("SubmitInterruptionCommand")).ShouldBe(("HumanOnlyOperation", null));
        Code(new InteractiveSessionRequiredException("ApproveCommand")).ShouldBe(("InteractiveSessionRequired", null));
        Code(new InvalidOperationException("something else")).ShouldBe(("Rejected", null));
    }

    [Fact]
    public void ValidationFailures_AreOneBlockerPerField_UnlessTheFieldWaitsForAnEarlierResult()
    {
        var failure = new ValidationException([new ValidationFailure("Name", "Name is required"), new ValidationFailure("ProjectId", "ProjectId must be positive")]);

        var (blockers, deferred) = PlanIssues.Of(failure, [new PlanReferenceSite("/projectId", "proj", "/id")]);

        blockers.Select(b => (b.Code, b.Field)).ShouldBe([("ValidationFailed", "Name")]);
        deferred.Select(d => (d.Code, d.Field)).ShouldBe([("ValidationFailed", "ProjectId")]);
    }

    [Fact]
    public void MessageOnlyValidationException_BecomesValidationFailedBlocker()
    {
        var blocker = PlanIssues.Of(new ValidationException("Trigger name is invalid."), []).Blockers.ShouldHaveSingleItem();

        blocker.Code.ShouldBe(PlanIssueCodes.ValidationFailed);
        blocker.Message.ShouldBe("Trigger name is invalid.");
    }

    [Theory]
    [InlineData(1, "a", false)]
    [InlineData(0, "a", true)]                // no operation
    [InlineData(51, null, true)]              // more than the cap
    [InlineData(1, "Bad Ref", true)]
    [InlineData(1, "9lives", true)]
    [InlineData(2, "same", true)]             // a ref used twice
    public void PlanShape_IsValidated(int count, string reference, bool refused)
    {
        var operations = Enumerable.Range(0, count).Select(i => new PlanOperationDto { Ref = reference ?? $"op{i}", OperationId = "X" }).ToList();

        var validate = () => new CreatePlanRequestValidator().ValidateMessage(new CreatePlanRequest { Operations = operations });

        if (refused) validate.ShouldThrow<ValidationException>();
        else validate.ShouldNotThrow();
    }

    private static (string Code, string ErrorKind) Code(Exception exception)
    {
        var blocker = PlanIssues.Of(exception, []).Blockers.ShouldHaveSingleItem();

        return (blocker.Code, blocker.ErrorKind);
    }
}
