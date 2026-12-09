using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.Deployments.ActionTypes;
using Squid.Message.Constants;
using Squid.Message.Enums.Deployments;
using Squid.Message.Models.Deployments.ActionTypes;
using Squid.Message.Requests;
using Squid.Message.Requests.Deployments.ActionTypes;
using Squid.UnitTests.Services.Deployments.Execution.ActionTypes;

namespace Squid.UnitTests.Services.Deployments.ActionTypes;

/// <summary>
/// The step-type catalog agents read, over the real descriptors (found by reflection, as the guards find them): every Supported type and no
/// Reserved one, narrowed by category and target kind, one type looked up ignoring case, and its JSON terse (defaults omitted, enums as names).
/// </summary>
public class ActionTypeServiceTests
{
    private readonly ActionTypeService _service = new(ActionTypeCatalog.Registry);

    private static IReadOnlyList<ActionTypeSpec> Supported => ActionTypeCatalog.Specs.Where(s => s.Status == ActionTypeStatus.Supported).ToList();

    private List<ActionTypeSummaryDto> Listed(ActionTypeCategory? category, ActionTargetKind? targetKind) => _service.List(new ListActionTypesRequest { Category = category, TargetKind = targetKind, Take = PagedRequest.MaxTake }).Items;

    [Fact]
    public void TheList_IsEverySupportedType_InTheRegistrysOrder_AndNoReservedOne()
    {
        var listed = Listed(null, null).Select(s => s.Type).ToList();

        listed.ShouldBe(Supported.Select(s => s.Type));
        listed.ShouldNotContain(SpecialVariables.ActionTypes.HttpRequest);
        listed.ShouldNotContain(SpecialVariables.ActionTypes.DeployRelease);
        listed.ShouldNotContain(SpecialVariables.ActionTypes.DeployIngress);
        ActionTypeCatalog.Specs.Count(s => s.Status == ActionTypeStatus.Reserved).ShouldBe(3, "the three handler-less constants are the Reserved ones");
    }

    [Fact]
    public void ALine_IsTheSpecWithoutItsPropertiesAndExample()
    {
        var spec = ActionTypeCatalog.Spec(SpecialVariables.ActionTypes.Script);
        var line = Listed(null, null).Single(s => s.Type == spec.Type);

        line.ShouldBe(new ActionTypeSummaryDto { Type = spec.Type, DisplayName = spec.DisplayName, Summary = spec.Summary, Category = spec.Category, Scope = spec.Scope, TargetKinds = spec.TargetKinds, RunsOn = spec.RunsOn, Package = spec.Package });
    }

    [Theory]
    [InlineData(ActionTypeCategory.Kubernetes)]
    [InlineData(ActionTypeCategory.OpenClaw)]
    [InlineData(ActionTypeCategory.Script)]
    [InlineData(ActionTypeCategory.Other)]
    public void ACategory_NarrowsTheList_ToItsSupportedTypes(ActionTypeCategory category)
    {
        Listed(category, null).Select(s => s.Type).ShouldBe(Supported.Where(s => s.Category == category).Select(s => s.Type));
    }

    [Theory]
    [InlineData(ActionTargetKind.KubernetesAgent)]
    [InlineData(ActionTargetKind.Ssh)]
    [InlineData(ActionTargetKind.Server)]
    public void ATargetKind_NarrowsTheList_ToTheTypesItsTransportRuns(ActionTargetKind kind)
    {
        var listed = Listed(null, kind);

        listed.ShouldNotBeEmpty();
        listed.Select(s => s.Type).ShouldBe(Supported.Where(s => s.TargetKinds.Contains(kind)).Select(s => s.Type));
    }

    [Fact]
    public void BothFilters_Apply_Together()
    {
        var listed = Listed(ActionTypeCategory.Kubernetes, ActionTargetKind.Ssh);

        listed.ShouldBeEmpty("no Kubernetes step runs over SSH");
        Listed(ActionTypeCategory.Script, ActionTargetKind.Ssh).Select(s => s.Type).ShouldBe([SpecialVariables.ActionTypes.Script]);
    }

    // The list is paged like every canonical list (PagedRequest): TotalCount counts every match, Items is the requested window, in the same order.
    [Theory]
    [InlineData(0, 5)]
    [InlineData(5, 5)]
    [InlineData(0, PagedRequest.MaxTake)]
    public void ThePage_IsAWindowOfTheList_AndTotalCountCountsEveryMatch(int skip, int take)
    {
        var page = _service.List(new ListActionTypesRequest { Skip = skip, Take = take });

        page.TotalCount.ShouldBe(Supported.Count);
        page.Items.Select(s => s.Type).ShouldBe(Supported.Skip(skip).Take(take).Select(s => s.Type));
    }

    [Fact]
    public void APagePastTheEnd_IsEmpty_ButStillCountsTheMatches()
    {
        var page = _service.List(new ListActionTypesRequest { Category = ActionTypeCategory.Script, Skip = 1000 });

        page.Items.ShouldBeEmpty();
        page.TotalCount.ShouldBe(Supported.Count(s => s.Category == ActionTypeCategory.Script));
    }

    [Theory]
    [InlineData("Squid.Script")]
    [InlineData("squid.script")]
    public void Get_AnswersTheFullSpec_IgnoringCase(string type)
    {
        var described = _service.Get(type);

        (described with { CommonProperties = null }).ShouldBe(ActionTypeCatalog.Spec(SpecialVariables.ActionTypes.Script));
        described.CommonProperties.ShouldBeSameAs(StepCommonPropertySpecs.All);
    }

    // Every type answers the same settings every step has, each saying where it is written; a type's own properties never carry a location.
    [Fact]
    public void ADescribedTypesJson_CarriesTheCommonProperties_WithTheirLocations()
    {
        var json = JsonSerializer.SerializeToNode(_service.Get(SpecialVariables.ActionTypes.Manual), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var common = json["commonProperties"]!.AsArray();
        var roles = common.Single(p => p!["key"]!.GetValue<string>() == SpecialVariables.Step.TargetRoles)!;
        var condition = common.Single(p => p!["key"]!.GetValue<string>() == StepCommonPropertySpecs.ConditionField)!;

        roles["location"]!.GetValue<string>().ShouldBe("StepProperty");
        condition["location"]!.GetValue<string>().ShouldBe("StepField");
        condition["allowedValues"]!.AsArray().Count.ShouldBe(4);
        common.Single(p => p!["key"]!.GetValue<string>() == StepCommonPropertySpecs.EnvironmentsField)!["type"]!.GetValue<string>().ShouldBe("IdList");
        json["properties"]!.AsArray().ShouldAllBe(p => !p!.AsObject().ContainsKey("location"));
    }

    [Theory]
    [InlineData(SpecialVariables.ActionTypes.HttpRequest)]
    [InlineData(SpecialVariables.ActionTypes.DeployRelease)]
    [InlineData(SpecialVariables.ActionTypes.DeployIngress)]
    [InlineData("Squid.Nope")]
    [InlineData("")]
    [InlineData(null)]
    public void Get_AnswersNothing_ForAReservedOrUnknownType(string type)
    {
        _service.Get(type).ShouldBeNull();
    }

    // What an agent reads is terse: a property left at its default (Required Never, not secret, no aliases) is not written, enums are names.
    [Fact]
    public void ASpecsJson_OmitsDefaults_AndWritesEnumsAsNames()
    {
        var json = JsonSerializer.SerializeToNode(_service.Get(SpecialVariables.ActionTypes.Script), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var body = json["properties"]!.AsArray().Single(p => p!["key"]!.GetValue<string>() == SpecialVariables.Action.ScriptBody)!.AsObject();
        var syntax = json["properties"]!.AsArray().Single(p => p!["key"]!.GetValue<string>() == SpecialVariables.Action.ScriptSyntax)!.AsObject();

        json["category"]!.GetValue<string>().ShouldBe("Script");
        json["targetKinds"]![0]!.GetValueKind().ShouldBe(JsonValueKind.String);
        body["required"]!.GetValue<string>().ShouldBe("When");
        body["requiredWhen"]!.GetValue<string>().ShouldBe($"{SpecialVariables.Action.ScriptSource}={SpecialVariables.ScriptSources.Inline}");
        body["type"]!.GetValue<string>().ShouldBe("Script");
        syntax.Select(p => p.Key).ShouldBe(["key", "type", "default", "allowedValues", "help"]);
    }
}
