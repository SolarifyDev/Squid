using System.Linq;
using System.Text.Json.Nodes;
using Squid.Api.AiAgents;
using Squid.Api.OpenApi;
using Squid.Api.Plans;
using Squid.Api.Routing;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Plans;
using Squid.Message.Commands.Deployments.Environment;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Commands.Plans;
using Squid.Message.Enums;
using Squid.Message.Requests.Deployments.Environment;
using Squid.Message.Requests.OctopusImport;

namespace Squid.UnitTests.OpenApi;

/// <summary>
/// The agent catalog over a hand-built route table: only operations whose message the binder binds are in it; each one carries the summary,
/// risk and agent facts the OpenAPI filters publish; a description splits the route parameters off the body, keeps the answer's data schema,
/// the permissions and the space behaviour, and gives an example call in the shape a plan operation takes.
/// </summary>
public class OperationCatalogTests
{
    private readonly OperationCatalog _catalog = Catalog();

    [Fact]
    public void OnlyOperationsTheBinderBinds_AreInTheCatalog()
    {
        _catalog.Operations.Select(o => o.Operation.OperationId).Order(StringComparer.Ordinal).ShouldBe(["Environment_Get", "Environment_List", "Environment_Update", "OctopusImport_Preview", "Plans_Apply"]);
        _catalog.Describe("Widgets_Derived").ShouldBeNull("its action builds the message itself, so an agent cannot name it");
        _catalog.Describe("Nope_Nothing").ShouldBeNull();
        _catalog.Describe(null).ShouldBeNull();
    }

    [Theory]
    [InlineData("Environment_Get", AgentOperationFacts.ReadKind, AgentOperationFacts.HowCallRead)]
    [InlineData("Environment_Update", AgentOperationFacts.ChangeKind, AgentOperationFacts.HowPreviewPlan)]
    [InlineData("Plans_Apply", AgentOperationFacts.ChangeKind, AgentOperationFacts.HowApplyPlan)]
    [InlineData("OctopusImport_Preview", AgentOperationFacts.ChangeKind, AgentOperationFacts.HowDirect)]   // a read that changes state: not a read for a ReadOnly space, and not plannable
    public void EachOperation_SaysWhatItIsAndHowAnAgentSendsIt(string operationId, string kind, string how)
    {
        var operation = _catalog.Operations.Single(o => o.Operation.OperationId == operationId).Operation;

        operation.Kind.ShouldBe(kind);
        operation.How.ShouldBe(how);
    }

    [Fact]
    public void AnOperation_CarriesTheFactsTheOpenApiFiltersPublish()
    {
        var update = _catalog.Operations.Single(o => o.Operation.OperationId == "Environment_Update");
        var published = AiAgentFilter.Describe(typeof(UpdateEnvironmentCommand), Plannable);

        update.Operation.Summary.ShouldBe("Update an environment.");
        update.Operation.HttpMethod.ShouldBe("PUT");
        update.Operation.Path.ShouldBe("/api/v2/environments/{id}");
        update.Operation.Risk.ShouldBe(ChangeRisk.Medium);
        update.Operation.Agent.PlanRequired.ShouldBe(((Microsoft.OpenApi.Any.OpenApiString)published["planRequired"]).Value);
        update.Operation.Agent.Plannable.ShouldBe(((Microsoft.OpenApi.Any.OpenApiBoolean)published["plannable"]).Value);
        update.Permissions.Select(p => p.Name).ShouldBe(["EnvironmentEdit"]);
        update.InteractiveSessionOnly.ShouldBeFalse();
    }

    [Fact]
    public void ADescription_SplitsTheRouteParametersOffTheBody()
    {
        var description = _catalog.Describe("Environment_Update");
        var body = JsonNode.Parse(description.InputSchema!.Value.GetRawText())!;

        description.RouteParameters.Select(p => p.Name).ShouldBe(["id"]);
        description.RouteParameters[0].Schema.GetProperty("type").GetString().ShouldBe("integer");
        body["properties"]!["id"].ShouldBeNull("the route fills it, whatever the body says");
        body["properties"]!["name"]!["type"]!.GetValue<string>().ShouldBe("string");
        description.Example.RouteValues["id"].GetInt32().ShouldBe(0);
        description.Example.Input!.Value.GetProperty("name").GetString().ShouldBe(string.Empty);
        description.Example.Input.Value.TryGetProperty("id", out _).ShouldBeFalse();
    }

    [Fact]
    public void ADescription_CarriesTheDataSchemaPermissionsAndSpace()
    {
        var description = _catalog.Describe("Environment_Update");
        var data = JsonNode.Parse(description.DataSchema!.Value.GetRawText())!;

        data["properties"]!["environment"]!["properties"]!["name"].ShouldNotBeNull();
        data.ToJsonString().ShouldNotContain("$ref");
        description.Permissions.ShouldHaveSingleItem().Name.ShouldBe("EnvironmentEdit");
        description.Space.Scoped.ShouldBeTrue();
        description.Space.Header.ShouldBe(SpaceScopeFilter.HeaderName);
        description.Operation.OperationId.ShouldBe("Environment_Update");
    }

    // A GET or DELETE binds its message from the query string (a body would be ignored); every other method from a JSON body.
    [Theory]
    [InlineData("Environment_List", "query")]
    [InlineData("Environment_Get", "query")]
    [InlineData("Environment_Update", "body")]
    [InlineData("Plans_Apply", "body")]
    public void ADescription_SaysWhereTheInputGoes(string operationId, string location)
    {
        var description = _catalog.Describe(operationId);

        description.InputLocation.ShouldBe(location);
        description.Example.InputLocation.ShouldBe(location);
    }

    [Fact]
    public void APagedListsInput_IsItsPagingAndFilters_ForTheQueryString()
    {
        var input = JsonNode.Parse(_catalog.Describe("Environment_List").InputSchema!.Value.GetRawText())!["properties"]!.AsObject();

        input.Select(p => p.Key).ShouldBe(["skip", "take", "spaceId"], ignoreOrder: true);
        _catalog.Describe("Environment_List").Example.Input!.Value.GetProperty("take").GetInt32().ShouldBeGreaterThanOrEqualTo(0);
    }

    [Fact]
    public void InputLocations_ArePinned()
    {
        (Squid.Message.Models.AiAgents.AgentOperationDescriptionDto.QueryInput, Squid.Message.Models.AiAgents.AgentOperationDescriptionDto.BodyInput).ShouldBe(("query", "body"));
    }

    [Fact]
    public void ADescription_IsBuiltOnce()
    {
        _catalog.Describe("Environment_Get").ShouldBeSameAs(_catalog.Describe("Environment_Get"));
    }

    // A message's [SeeAlso] is the description's see: the step commands point at the step-type tools; a message without one has none.
    [Fact]
    public void ADescription_CarriesTheMessagesSeeAlsoHint()
    {
        (Type, Type)[] handled = [(typeof(CreateDeploymentStepCommand), typeof(CreateDeploymentStepResponse)), (typeof(UpdateDeploymentStepCommand), typeof(UpdateDeploymentStepResponse))];
        var messages = new MediatorMessageCatalog(handled);
        var provider = FakeApiDescriptions.Provider(Canonical("POST", "api/v2/deployment-processes/{processId}/steps", typeof(CreateDeploymentStepCommand), "DeploymentStep_Create"), Canonical("PUT", "api/v2/deployment-processes/{processId}/steps/{id}", typeof(UpdateDeploymentStepCommand), "DeploymentStep_Update"));
        var catalog = new OperationCatalog(new CanonicalOperations(provider, new OperationMessages(messages)), messages, Plannable, OpenApiSchemaFlattenerTests.Generator());

        foreach (var operationId in new[] { "DeploymentStep_Create", "DeploymentStep_Update" })
        {
            catalog.Describe(operationId).See.ShouldBe(StepTypeHints.DescribeActions, operationId);
            catalog.Describe(operationId).See.ShouldContain("squid_list_step_types");
            catalog.Describe(operationId).See.ShouldContain("squid_describe_step_type");
        }

        _catalog.Describe("Environment_Update").See.ShouldBeNull();
    }

    private static readonly IPlannableOperations Plannable = new DeclaredPlannableOperations();

    private static OperationCatalog Catalog()
    {
        (Type, Type)[] handled = [(typeof(UpdateEnvironmentCommand), typeof(UpdateEnvironmentResponse)), (typeof(GetEnvironmentRequest), typeof(GetEnvironmentResponse)), (typeof(ApplyPlanCommand), typeof(ApplyPlanResponse)), (typeof(GetOctopusImportPreviewRequest), typeof(GetOctopusImportPreviewResponse)), (typeof(ListEnvironmentsRequest), typeof(ListEnvironmentsResponse))];
        var messages = new MediatorMessageCatalog(handled);
        var provider = FakeApiDescriptions.Provider(
            Canonical("PUT", "api/v2/environments/{id}", typeof(UpdateEnvironmentCommand), "Environment_Update"),
            Canonical("GET", "api/v2/environments/{id}", typeof(GetEnvironmentRequest), "Environment_Get"),
            Canonical("GET", "api/v2/environments", typeof(ListEnvironmentsRequest), "Environment_List"),
            Canonical("POST", "api/v2/plans/apply", typeof(ApplyPlanCommand), "Plans_Apply"),
            Canonical("GET", "api/v2/octopus-imports/preview", typeof(GetOctopusImportPreviewRequest), "OctopusImport_Preview"),
            Canonical("POST", "api/v2/widgets/derived", null, "Widgets_Derived").Returning(typeof(UpdateEnvironmentResponse)),
            FakeApiDescriptions.Of("POST", "api/environments/update", typeof(UpdateEnvironmentCommand)));

        return new OperationCatalog(new CanonicalOperations(provider, new OperationMessages(messages)), messages, Plannable, OpenApiSchemaFlattenerTests.Generator());
    }

    private static Microsoft.AspNetCore.Mvc.ApiExplorer.ApiDescription Canonical(string method, string path, Type message, string operationId) => FakeApiDescriptions.Of(method, path, message, "List", new CanonicalRouteMetadata(operationId));
}
