using System.Linq;
using System.Text.Json;
using Squid.Api.OpenApi;
using Squid.Api.Plans;
using Squid.Api.Routing;
using Squid.Core.Services.Plans;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Message.Commands.Deployments.Environment;
using Squid.Message.Commands.ProjectTriggers;
using Squid.Message.Models.Plans;
using Squid.Message.Requests.Deployments.Environment;
using Squid.Message.Requests.ProjectTriggers;
using Squid.UnitTests.OpenApi;

namespace Squid.UnitTests.Services.Plans;

/// <summary>
/// The API's operation binder over a hand-built canonical route table: an operation binds exactly as its route would (body, then route values
/// over it with the canonical rule), finds the canonical read on the same route, and refuses what it cannot bind under a stable code.
/// </summary>
public class OperationBinderTests
{
    private readonly OperationBinder _binder = Binder();

    [Fact]
    public void Update_BindsTheBody_ThenTheRouteValueOverIt_AndFindsTheReadOnTheSameRoute()
    {
        var bound = _binder.Bind(Operation("Environment_Update", """{"id":99,"name":"Production","sortOrder":3}""", ("id", "5")));

        var command = bound.Message.ShouldBeOfType<UpdateEnvironmentCommand>();
        command.Id.ShouldBe(5, "the route is the authority on which resource");
        command.Name.ShouldBe("Production");
        command.SortOrder.ShouldBe(3);
        bound.HttpMethod.ShouldBe("PUT");
        bound.ResponseType.ShouldBe(typeof(UpdateEnvironmentResponse));
        bound.RouteProperties.ShouldBe(["Id"]);
        bound.References.ShouldBeEmpty();
        bound.ReadCounterpart.Message.ShouldBeOfType<GetEnvironmentRequest>().Id.ShouldBe(5);
        bound.ReadCounterpart.ResponseType.ShouldBe(typeof(GetEnvironmentResponse));
    }

    [Fact]
    public void Delete_BindsTheRouteIdIntoItsCollection_AndReadsTheResourceItDeletes()
    {
        var bound = _binder.Bind(Operation("Environment_Delete", null, ("id", "5")));

        bound.Message.ShouldBeOfType<DeleteEnvironmentsCommand>().Ids.ShouldBe([5]);
        bound.Deletes.ShouldBeTrue();
        bound.ReadCounterpart.Message.ShouldBeOfType<GetEnvironmentRequest>().Id.ShouldBe(5);
    }

    [Fact]
    public void Create_HasNoReadToCompareWith()
    {
        var bound = _binder.Bind(Operation("Environment_Create", """{"name":"Dev"}"""));

        bound.Message.ShouldBeOfType<CreateEnvironmentCommand>().Name.ShouldBe("Dev");
        bound.Creates.ShouldBeTrue();
        bound.ReadCounterpart.ShouldBeNull();
    }

    [Fact]
    public void References_BindToPlaceholders_InTheBodyTheRouteAndTheRead()
    {
        var bound = _binder.Bind(Operation("Environment_Update", """{"name":{"$ref":"env","path":"/environment/name"}}""", ("id", """{"$ref":"env","path":"/environment/id"}""")));

        var command = bound.Message.ShouldBeOfType<UpdateEnvironmentCommand>();
        command.Id.ShouldBe(0);
        command.Name.ShouldBe(string.Empty);
        bound.References.Select(r => r.Field).ShouldBe(["/name", "/id"]);
        bound.ReadCounterpart.References.ShouldHaveSingleItem().Field.ShouldBe("/id");
    }

    [Theory]
    [InlineData("Nope_Missing", null, null, "UnknownOperation")]
    [InlineData("Widgets_Derived", null, null, "OperationNotPlannable")]
    [InlineData("Environment_Update", """{"name":"x"}""", null, "MissingRouteValue")]
    [InlineData("Environment_Update", """[1]""", "5", "InvalidBody")]
    [InlineData("Environment_Update", """{"sortOrder":"high"}""", "5", "InvalidBody")]
    [InlineData("Environment_Update", """{"name":"x"}""", "\"five\"", "InvalidBody")]
    public void WhatCannotBeBound_IsRefusedUnderAStableCode(string operationId, string body, string routeId, string code)
    {
        var routeValues = routeId == null ? [] : new[] { ("id", routeId) };

        var refused = Should.Throw<PlanOperationRejectedException>(() => _binder.Bind(Operation(operationId, body, routeValues)));

        refused.Issues.ShouldHaveSingleItem().Code.ShouldBe(code);
    }

    [Fact]
    public void UpdateAndDeleteTrigger_CopyProjectIdIntoReadCounterpart_AndPropagateReferences()
    {
        var update = _binder.Bind(Operation("ProjectTrigger_Update", """{"projectId":41,"name":"Daily","triggerType":"Scheduled","actionType":"DeployNewRelease","expectedRevision":2,"configuration":{"schemaVersion":1}}""", ("id", "7")));
        var updateRead = update.ReadCounterpart.Message.ShouldBeOfType<GetProjectTriggerRequest>();

        updateRead.TriggerId.ShouldBe(7);
        updateRead.ProjectId.ShouldBe(41);
        update.ReadCounterpart.References.ShouldBeEmpty();

        var delete = _binder.Bind(Operation("ProjectTrigger_Delete", """{"projectId":41,"expectedRevision":1}""", ("id", "7")));
        var deleteRead = delete.ReadCounterpart.Message.ShouldBeOfType<GetProjectTriggerRequest>();

        deleteRead.TriggerId.ShouldBe(7);
        deleteRead.ProjectId.ShouldBe(41);

        var deferred = _binder.Bind(Operation("ProjectTrigger_Update", """{"projectId":{"$ref":"proj","path":"/id"},"name":"Daily","triggerType":"Scheduled","actionType":"DeployNewRelease","expectedRevision":2,"configuration":{"schemaVersion":1}}""", ("id", "7")));

        deferred.ReadCounterpart.References.ShouldHaveSingleItem().Field.ShouldBe("/projectId");
    }

    private static PlanOperationDto Operation(string operationId, string body, params (string Name, string Value)[] routeValues) => new()
    {
        Ref = "op",
        OperationId = operationId,
        Body = body == null ? null : JsonDocument.Parse(body).RootElement,
        RouteValues = routeValues.ToDictionary(r => r.Name, r => JsonDocument.Parse(r.Value).RootElement)
    };

    private static OperationBinder Binder()
    {
        (Type, Type)[] handled = [(typeof(UpdateEnvironmentCommand), typeof(UpdateEnvironmentResponse)), (typeof(DeleteEnvironmentsCommand), typeof(DeleteEnvironmentsResponse)), (typeof(CreateEnvironmentCommand), typeof(CreateEnvironmentResponse)), (typeof(GetEnvironmentRequest), typeof(GetEnvironmentResponse)), (typeof(UpdateProjectTriggerCommand), typeof(UpdateProjectTriggerResponse)), (typeof(DeleteProjectTriggerCommand), typeof(DeleteProjectTriggerResponse)), (typeof(GetProjectTriggerRequest), typeof(GetProjectTriggerResponse))];
        var catalog = new MediatorMessageCatalog(handled);
        var provider = FakeApiDescriptions.Provider(
            Canonical("POST", "api/v2/environments", typeof(CreateEnvironmentCommand), "Environment_Create"),
            Canonical("PUT", "api/v2/environments/{id}", typeof(UpdateEnvironmentCommand), "Environment_Update"),
            Canonical("DELETE", "api/v2/environments/{id}", typeof(DeleteEnvironmentsCommand), "Environment_Delete"),
            Canonical("GET", "api/v2/environments/{id}", typeof(GetEnvironmentRequest), "Environment_Get"),
            Canonical("PUT", "api/v2/project-triggers/{id}", typeof(UpdateProjectTriggerCommand), "ProjectTrigger_Update"),
            Canonical("DELETE", "api/v2/project-triggers/{id}", typeof(DeleteProjectTriggerCommand), "ProjectTrigger_Delete"),
            Canonical("GET", "api/v2/project-triggers/{id}", typeof(GetProjectTriggerRequest), "ProjectTrigger_Get"),
            Canonical("POST", "api/v2/widgets/derived", null, "Widgets_Derived").Returning(typeof(UpdateEnvironmentResponse)),
            FakeApiDescriptions.Of("POST", "api/environments/update", typeof(UpdateEnvironmentCommand)));

        return new OperationBinder(new CanonicalOperations(provider, new OperationMessages(catalog)), catalog);
    }

    private static Microsoft.AspNetCore.Mvc.ApiExplorer.ApiDescription Canonical(string method, string path, Type message, string operationId) => FakeApiDescriptions.Of(method, path, message, "List", new CanonicalRouteMetadata(operationId));
}
