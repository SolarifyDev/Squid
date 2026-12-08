using System.Linq;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using Squid.Message.Models.Deployments.Process;
using Squid.Message.Models.Deployments.Variable;

namespace Squid.UnitTests.Services.Deployments.Execution.ActionTypes;

/// <summary>
/// The settings every step has (<see cref="StepCommonPropertySpecs"/>), against the readers that act on them: each step property key changes what
/// its reader answers, each condition and start trigger value is one the pipeline tells apart, and every line is as terse as a type's own.
/// </summary>
public class StepCommonPropertySpecsTests
{
    /// <summary>Each step property key, a value to set, and the reader that runs on it: set, the reader answers differently from unset.</summary>
    private static readonly IReadOnlyDictionary<string, (string Value, Func<DeploymentStepDto, object> Read)> Readers = new Dictionary<string, (string, Func<DeploymentStepDto, object>)>
    {
        [SpecialVariables.Step.TargetRoles] = ("web", s => StepEligibilityEvaluator.ShouldExecuteStep(s, ["db"], previousStepSucceeded: true)),
        [SpecialVariables.Step.RunOnServer] = ("True", s => RunOnServerEvaluator.IsRunOnServer(s)),
        [SpecialVariables.Step.ConditionExpression] = ("False", s => StepEligibilityEvaluator.ShouldExecuteStep(s, null, true, [])),
        [SpecialVariables.Step.MaxParallelism] = ("2", s => TargetParallelExecutor.ParseMaxParallelism(s)),
        [SpecialVariables.Step.Timeout] = ("90", s => StepTimeoutParser.ParseTimeout(s)),
        [SpecialVariables.Step.RetriesEnabled] = ("True", s => StepRetryPolicy.FromStep(s)),
        [SpecialVariables.Step.RetriesCount] = ("3", s => StepRetryPolicy.FromStep(s))
    };

    public static TheoryData<string> StepPropertyKeys()
    {
        var data = new TheoryData<string>();

        foreach (var key in StepCommonPropertySpecs.StepPropertyKeys) data.Add(key);

        return data;
    }

    [Fact]
    public void EveryStepPropertyKey_HasAReaderHere()
    {
        StepCommonPropertySpecs.StepPropertyKeys.ShouldBe(Readers.Keys, ignoreOrder: true, "a step property the spec declares needs its reader named here, so the guard proves something reads it");
    }

    [Theory]
    [MemberData(nameof(StepPropertyKeys))]
    public void EachStepPropertyKey_ChangesWhatItsReaderAnswers(string key)
    {
        var (value, read) = Readers[key];
        var unset = Step(StepCommonPropertySpecs.Conditions.Variable, key == SpecialVariables.Step.RetriesCount);
        var set = Step(StepCommonPropertySpecs.Conditions.Variable, key == SpecialVariables.Step.RetriesCount);

        set.Properties.Add(new DeploymentStepPropertyDto { PropertyName = key, PropertyValue = value });

        read(set).ShouldNotBe(read(unset), $"setting {key} to {value} should change what its reader answers");
    }

    [Theory]
    [InlineData(StepCommonPropertySpecs.Conditions.Success, false, true, StepSkipReason.SuccessConditionNotMet)]
    [InlineData(StepCommonPropertySpecs.Conditions.Failure, true, true, StepSkipReason.FailureConditionNotMet)]
    [InlineData(StepCommonPropertySpecs.Conditions.Always, false, false, StepSkipReason.None)]
    [InlineData(StepCommonPropertySpecs.Conditions.Variable, true, true, StepSkipReason.VariableConditionFalse)]
    public void EachConditionValue_IsOneThePipelineActsOn(string condition, bool previousSucceeded, bool skipped, StepSkipReason reason)
    {
        var step = Step(condition);

        step.Properties.Add(new DeploymentStepPropertyDto { PropertyName = SpecialVariables.Step.ConditionExpression, PropertyValue = "False" });

        var result = StepEligibilityEvaluator.EvaluateStep(step, null, previousSucceeded, new List<VariableDto>());

        result.ShouldExecute.ShouldBe(!skipped);
        result.SkipReason.ShouldBe(reason);
    }

    [Fact]
    public void TheConditionValues_AreTheDeclaredOnes_AndTheDefaultRunsAsAnEmptyCondition()
    {
        Spec(StepCommonPropertySpecs.ConditionField).AllowedValues.Select(v => v.Value).ShouldBe([StepCommonPropertySpecs.Conditions.Success, StepCommonPropertySpecs.Conditions.Failure, StepCommonPropertySpecs.Conditions.Always, StepCommonPropertySpecs.Conditions.Variable]);
        StepEligibilityEvaluator.EvaluateStep(Step(Spec(StepCommonPropertySpecs.ConditionField).Default), null, false).SkipReason.ShouldBe(StepEligibilityEvaluator.EvaluateStep(Step(null), null, false).SkipReason);
    }

    [Fact]
    public void StartWithPrevious_RunsAStepWithTheOneBefore_TheDefaultDoesNot()
    {
        var spec = Spec(StepCommonPropertySpecs.StartTriggerField);

        StepBatcher.BatchSteps([Step(null), Triggered(SpecialVariables.StartTriggers.StartWithPrevious)]).Count.ShouldBe(1);
        StepBatcher.BatchSteps([Step(null), Triggered(spec.Default)]).Count.ShouldBe(2);
        spec.AllowedValues.Select(v => v.Value).ShouldBe([SpecialVariables.StartTriggers.StartAfterPrevious, SpecialVariables.StartTriggers.StartWithPrevious]);
    }

    [Fact]
    public void EveryLine_IsTerse_AndEveryKeyIsOncePerLocation()
    {
        foreach (var property in StepCommonPropertySpecs.All)
        {
            property.Help.ShouldNotBeNullOrWhiteSpace(property.Key);
            property.Help.Length.ShouldBeLessThanOrEqualTo(160, property.Key);
            property.Location.ShouldNotBe(PropertyLocation.ActionProperty, $"{property.Key}: a common property is a step property or a field, never a type's action property");
        }

        StepCommonPropertySpecs.All.GroupBy(p => (p.Location, p.Key)).ShouldAllBe(g => g.Count() == 1);
    }

    [Fact]
    public void NoActionTypeDeclares_AStepProperty()
    {
        ActionTypeCatalog.Specs.SelectMany(s => s.Properties.Select(p => (s.Type, p.Key))).Where(p => StepCommonPropertySpecs.StepPropertyKeys.Contains(p.Key)).ShouldBeEmpty();
    }

    [Fact]
    public void TheCatalogsOwnSpecs_CarryNoCommonProperties()
    {
        ActionTypeCatalog.Specs.ShouldAllBe(s => s.CommonProperties == null);
    }

    private static PropertySpec Spec(string key) => StepCommonPropertySpecs.All.Single(p => p.Key == key && p.Location == PropertyLocation.StepField);

    private static DeploymentStepDto Triggered(string startTrigger) => new() { Name = "step", StartTrigger = startTrigger };

    private static DeploymentStepDto Step(string condition, bool retriesOn = false)
    {
        var step = new DeploymentStepDto { Name = "step", Condition = condition };

        if (retriesOn) step.Properties.Add(new DeploymentStepPropertyDto { PropertyName = SpecialVariables.Step.RetriesEnabled, PropertyValue = "True" });

        return step;
    }
}
