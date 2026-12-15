using System.Linq;
using System.Text.Json;
using FluentValidation;
using Mediator.Net.Context;
using Mediator.Net.Contracts;
using Squid.Api.AiAgents;
using Squid.Api.OpenApi;
using Squid.Api.Plans;
using Squid.Api.Routing;
using Squid.Core.Middlewares.Authorization;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.AiAgents.Contract;
using Squid.Core.Services.Authorization;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Authorization.Scopes;
using Squid.Core.Services.Common.Exceptions;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.Deployments.Runbooks.Exceptions;
using Squid.Core.Services.Identity;
using Squid.Core.Services.Plans;
using Squid.Core.Validators.Deployments.Process.Step;
using Squid.Message.Attributes;
using Squid.Message.Commands.Deployments.Environment;
using Squid.Message.Commands.Deployments.Process.Step;
using Squid.Message.Commands.Deployments.Runbook;
using Squid.Message.Enums;
using Squid.Message.Models.AiAgents;
using Squid.Message.Models.Authorization;
using Squid.Message.Models.Plans;
using Squid.Message.Requests.Deployments.Environment;
using Squid.Message.Requests.Deployments.Process.Step;
using Squid.Message.Requests.Deployments.Runbook;
using Squid.UnitTests.OpenApi;

namespace Squid.UnitTests.Services.Plans;

public class RunbookPlanContractTests
{
    [Fact]
    public void RequiresPermissionAttribute_ForMessage_SwitchesToInRunbookContextWhenDeferred()
    {
        var attr = new RequiresPermissionAttribute(Permission.ProcessEdit) { InRunbookContext = Permission.RunbookEdit };
        var stepCmd = new CreateDeploymentStepCommand { ProcessId = 0, RunbookId = 0 };
        var envCmd = new UpdateEnvironmentCommand { Id = 1 };

        attr.ForMessage(stepCmd).ShouldBe(Permission.ProcessEdit);
        attr.ForMessage(stepCmd, deferredRunbookContext: false).ShouldBe(Permission.ProcessEdit);
        attr.ForMessage(stepCmd, deferredRunbookContext: true).ShouldBe(Permission.RunbookEdit);
        attr.ForMessage(envCmd, deferredRunbookContext: true).ShouldBe(Permission.ProcessEdit);
    }

    [Fact]
    public void PlanReferences_MarkDeferred_TracksRunbookIdPerInstance_AndUnmarksCleanly()
    {
        var cmd1 = new CreateDeploymentStepCommand { ProcessId = 0, RunbookId = 0 };
        var cmd2 = new CreateDeploymentStepCommand { ProcessId = 0, RunbookId = 0 };

        PlanReferences.HasDeferredRunbookContext(cmd1).ShouldBeFalse();

        PlanReferences.MarkDeferred(cmd1, [new PlanReferenceSite("/runbookId", "rb", "/id")]);

        PlanReferences.HasDeferredRunbookContext(cmd1).ShouldBeTrue();
        PlanReferences.HasDeferredRunbookContext(cmd2).ShouldBeFalse();

        PlanReferences.UnmarkDeferred(cmd1);

        PlanReferences.HasDeferredRunbookContext(cmd1).ShouldBeFalse();

        // A reference on another field (processId only) must not activate Runbook context.
        PlanReferences.MarkDeferred(cmd1, [new PlanReferenceSite("/processId", "rb", "/processId")]);
        PlanReferences.HasDeferredRunbookContext(cmd1).ShouldBeFalse();
        PlanReferences.UnmarkDeferred(cmd1);
    }

    [Fact]
    public async Task AuthorizationSpecification_DeferredRunbookIdPlaceholder_AuthorizesRunbookEditInsteadOfProcessEdit()
    {
        var auth = new Mock<IAuthorizationService>();
        var currentUser = new Mock<ICurrentUser>();
        var targets = new Mock<IMessageScopeTargetResolver>();
        var scopeContext = new Mock<IResourceScopeContext>();

        currentUser.Setup(u => u.Id).Returns(10);
        auth.Setup(a => a.AuthorizeAsync(It.IsAny<MessageAuthorizationRequest>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);

        var spec = new AuthorizationSpecification<IContext<IMessage>>(auth.Object, currentUser.Object, targets.Object, scopeContext.Object);
        var command = new CreateDeploymentStepCommand { ProcessId = 0, RunbookId = 0, ProjectId = 5, SpaceId = 1 };
        var context = new Mock<IContext<IMessage>>();
        context.Setup(c => c.Message).Returns(command);

        PlanReferences.MarkDeferred(command, [new PlanReferenceSite("/processId", "rb", "/processId"), new PlanReferenceSite("/runbookId", "rb", "/id")]);
        try
        {
            await spec.BeforeExecute(context.Object, CancellationToken.None);
        }
        finally
        {
            PlanReferences.UnmarkDeferred(command);
        }

        auth.Verify(a => a.AuthorizeAsync(
            It.Is<MessageAuthorizationRequest>(r => r.Permissions.Single() == Permission.RunbookEdit),
            It.IsAny<CancellationToken>()), Times.Once);

        // Without deferred marker, RunbookId = 0 still requires ProcessEdit.
        await spec.BeforeExecute(context.Object, CancellationToken.None);

        auth.Verify(a => a.AuthorizeAsync(
            It.Is<MessageAuthorizationRequest>(r => r.Permissions.Single() == Permission.ProcessEdit),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public void OperationCatalog_PopulatesInRunbookContextForSharedStepOperations_AndOmitsWhenNull()
    {
        var catalog = BuildCatalog();

        var createStep = catalog.Operations.Single(o => o.Operation.OperationId == "DeploymentStep_CreateDeploymentStep");
        var createPerm = createStep.Permissions.ShouldHaveSingleItem();
        createPerm.Name.ShouldBe(nameof(Permission.ProcessEdit));
        createPerm.InRunbookContext.ShouldBe(nameof(Permission.RunbookEdit));

        var createDescPerm = catalog.Describe("DeploymentStep_CreateDeploymentStep").Permissions.ShouldHaveSingleItem();
        createDescPerm.Name.ShouldBe(nameof(Permission.ProcessEdit));
        createDescPerm.InRunbookContext.ShouldBe(nameof(Permission.RunbookEdit));

        var getStepPerm = catalog.Describe("DeploymentStep_GetProcessStep").Permissions.ShouldHaveSingleItem();
        getStepPerm.Name.ShouldBe(nameof(Permission.ProcessView));
        getStepPerm.InRunbookContext.ShouldBe(nameof(Permission.RunbookView));

        var envPerm = catalog.Describe("Environment_Update").Permissions.ShouldHaveSingleItem();
        envPerm.Name.ShouldBe(nameof(Permission.EnvironmentEdit));
        envPerm.InRunbookContext.ShouldBeNull();
        JsonSerializer.Serialize(envPerm).ShouldNotContain("InRunbookContext");
        JsonSerializer.Serialize(envPerm).ShouldNotContain("inRunbookContext");
    }

    [Fact]
    public void OperationSearch_Visible_HonorsInRunbookContextForRunbookOnlyCallers()
    {
        var catalog = BuildCatalog();
        var runbookEditorOnly = new HashSet<string> { nameof(Permission.RunbookEdit), nameof(Permission.RunbookView) };
        var processEditorOnly = new HashSet<string> { nameof(Permission.ProcessEdit), nameof(Permission.ProcessView) };
        var unprivileged = new HashSet<string>();

        var forRunbookCaller = OperationSearch.Visible(catalog.Operations, runbookEditorOnly, null)
            .Select(o => o.Operation.OperationId)
            .ToList();
        forRunbookCaller.ShouldContain("DeploymentStep_CreateDeploymentStep");
        forRunbookCaller.ShouldContain("DeploymentStep_UpdateDeploymentStep");
        forRunbookCaller.ShouldContain("DeploymentStep_GetProcessStep");
        forRunbookCaller.ShouldNotContain("Environment_Update");

        var forProcessCaller = OperationSearch.Visible(catalog.Operations, processEditorOnly, null)
            .Select(o => o.Operation.OperationId)
            .ToList();
        forProcessCaller.ShouldContain("DeploymentStep_CreateDeploymentStep");
        forProcessCaller.ShouldContain("DeploymentStep_GetProcessStep");

        var forUnprivileged = OperationSearch.Visible(catalog.Operations, unprivileged, null)
            .Select(o => o.Operation.OperationId)
            .ToList();
        forUnprivileged.ShouldBeEmpty();
    }

    [Fact]
    public void OperationBinder_RunbookStepUpdateAndDelete_CopyRunbookIdAndProjectIdToReadCounterpart()
    {
        var binder = BuildBinder();

        var update = binder.Bind(Operation(
            "DeploymentStep_UpdateDeploymentStep",
            """{"projectId":3,"runbookId":7,"step":{"name":"Step A"}}""",
            ("processId", "10"),
            ("id", "20")));

        var updateRead = update.ReadCounterpart.ShouldNotBeNull().Message.ShouldBeOfType<GetDeploymentStepRequest>();
        updateRead.Id.ShouldBe(20);
        updateRead.ProcessId.ShouldBe(10);
        updateRead.RunbookId.ShouldBe(7);
        updateRead.ProjectId.ShouldBe(3);
        update.ReadCounterpart.References.ShouldBeEmpty();

        var delete = binder.Bind(Operation(
            "DeploymentStep_DeleteDeploymentSteps",
            """{"projectId":3,"runbookId":7}""",
            ("processId", "10"),
            ("id", "20")));

        var deleteRead = delete.ReadCounterpart.ShouldNotBeNull().Message.ShouldBeOfType<GetDeploymentStepRequest>();
        deleteRead.Id.ShouldBe(20);
        deleteRead.ProcessId.ShouldBe(10);
        deleteRead.RunbookId.ShouldBe(7);
        deleteRead.ProjectId.ShouldBe(3);

        // Project deployment step without RunbookId keeps RunbookId null on the read counterpart.
        var projectUpdate = binder.Bind(Operation(
            "DeploymentStep_UpdateDeploymentStep",
            """{"projectId":3,"step":{"name":"Project step"}}""",
            ("processId", "10"),
            ("id", "20")));

        var projectRead = projectUpdate.ReadCounterpart.ShouldNotBeNull().Message.ShouldBeOfType<GetDeploymentStepRequest>();
        projectRead.RunbookId.ShouldBeNull();
        projectRead.ProjectId.ShouldBe(3);
    }

    [Fact]
    public void OperationBinder_DeferredRunbookIdOnStepUpdate_PropagatesReferenceToReadCounterpart()
    {
        var binder = BuildBinder();

        var update = binder.Bind(Operation(
            "DeploymentStep_UpdateDeploymentStep",
            """{"projectId":3,"runbookId":{"$ref":"rb","path":"/id"},"step":{"name":"Step A"}}""",
            ("processId", "10"),
            ("id", "20")));

        update.ReadCounterpart.ShouldNotBeNull();
        update.ReadCounterpart.References.ShouldContain(r => r.Field == "/runbookId" && r.Ref == "rb");
    }

    [Fact]
    public void OperationBinder_UpdateAndDeleteRunbook_BindGetRunbookReadCounterpartWithProjectId()
    {
        var binder = BuildBinder();

        var update = binder.Bind(Operation(
            "Runbook_Update",
            """{"projectId":11,"runbook":{"name":"Updated"}}""",
            ("id", "21")));

        var updateRead = update.ReadCounterpart.ShouldNotBeNull().Message.ShouldBeOfType<GetRunbookRequest>();
        updateRead.Id.ShouldBe(21);
        updateRead.ProjectId.ShouldBe(11);

        var delete = binder.Bind(Operation(
            "Runbook_Delete",
            """{"projectId":11}""",
            ("id", "21")));

        var deleteRead = delete.ReadCounterpart.ShouldNotBeNull().Message.ShouldBeOfType<GetRunbookRequest>();
        deleteRead.Id.ShouldBe(21);
        deleteRead.ProjectId.ShouldBe(11);
    }

    [Fact]
    public void PlanIssues_MapsIResourceNotFoundExceptions_ToNotFoundCode_WithPublicMessage()
    {
        var stepNotFound = PlanIssues.Single(new DeploymentEntityNotFoundException("DeploymentStep", 99));
        stepNotFound.Code.ShouldBe(PlanIssueCodes.NotFound);
        stepNotFound.Message.ShouldBe(ResourceNotFoundException.PublicMessage);

        var runbookNotFound = PlanIssues.Single(new RunbookEntityNotFoundException("Runbook", 99));
        runbookNotFound.Code.ShouldBe(PlanIssueCodes.NotFound);
        runbookNotFound.Message.ShouldBe(ResourceNotFoundException.PublicMessage);

        var resourceNotFound = PlanIssues.Single(new ResourceInUngrantedSpaceException(2, 1));
        resourceNotFound.Code.ShouldBe(PlanIssueCodes.NotFound);
        resourceNotFound.Message.ShouldBe(ResourceNotFoundException.PublicMessage);
    }

    [Fact]
    public void PlanIssues_MapsRunbookConflictExceptions_ToConflictCode()
    {
        var nameConflict = new RunbookNameConflictException("Restart");
        nameConflict.ShouldBeAssignableTo<IResourceConflictException>();
        PlanIssues.Single(nameConflict).Code.ShouldBe(PlanIssueCodes.Conflict);

        var conflict = new RunbookConflictException("runbook.conflict", "Already published.");
        conflict.ShouldBeAssignableTo<IResourceConflictException>();
        PlanIssues.Single(conflict).Code.ShouldBe(PlanIssueCodes.Conflict);
    }

    [Fact]
    public void DeleteDeploymentStepCommand_WithRefPlaceholders_DefersValidationInsteadOfRejecting()
    {
        var binder = BuildBinder();
        var bound = binder.Bind(Operation(
            "DeploymentStep_DeleteDeploymentSteps",
            """{"projectId":3,"runbookId":{"$ref":"rb","path":"/id"}}""",
            ("processId", """{"$ref":"rb","path":"/processId"}"""),
            ("id", """{"$ref":"step","path":"/id"}""")));

        var command = bound.Message.ShouldBeOfType<DeleteDeploymentStepCommand>();
        var validation = new DeleteDeploymentStepCommandValidator().Validate(command);

        validation.IsValid.ShouldBeFalse();

        var (blockers, deferred) = PlanIssues.Of(new ValidationException(validation.Errors), bound.References);

        blockers.ShouldBeEmpty();
        deferred.Select(d => d.Field).ShouldBe(["Ids[0]", "ProcessId", "RunbookId"], ignoreOrder: true);
    }

    private static PlanOperationDto Operation(string operationId, string body, params (string Name, string Value)[] routeValues) => new()
    {
        Ref = "op",
        OperationId = operationId,
        Body = body == null ? null : JsonDocument.Parse(body).RootElement,
        RouteValues = routeValues.ToDictionary(r => r.Name, r => JsonDocument.Parse(r.Value).RootElement)
    };

    private static (CanonicalOperations Operations, MediatorMessageCatalog Catalog) RouteTable()
    {
        (Type, Type)[] handled =
        [
            (typeof(CreateDeploymentStepCommand), typeof(CreateDeploymentStepResponse)),
            (typeof(UpdateDeploymentStepCommand), typeof(UpdateDeploymentStepResponse)),
            (typeof(DeleteDeploymentStepCommand), typeof(DeleteDeploymentStepResponse)),
            (typeof(GetDeploymentStepRequest), typeof(GetDeploymentStepResponse)),
            (typeof(UpdateRunbookCommand), typeof(UpdateRunbookResponse)),
            (typeof(DeleteRunbookCommand), typeof(DeleteRunbookResponse)),
            (typeof(GetRunbookRequest), typeof(GetRunbookResponse)),
            (typeof(UpdateEnvironmentCommand), typeof(UpdateEnvironmentResponse)),
            (typeof(GetEnvironmentRequest), typeof(GetEnvironmentResponse))
        ];
        var catalog = new MediatorMessageCatalog(handled);
        var provider = FakeApiDescriptions.Provider(
            Canonical("POST", "api/v2/deployment-processes/{processId}/steps", typeof(CreateDeploymentStepCommand), "DeploymentStep_CreateDeploymentStep"),
            Canonical("PUT", "api/v2/deployment-processes/{processId}/steps/{id}", typeof(UpdateDeploymentStepCommand), "DeploymentStep_UpdateDeploymentStep"),
            Canonical("DELETE", "api/v2/deployment-processes/{processId}/steps/{id}", typeof(DeleteDeploymentStepCommand), "DeploymentStep_DeleteDeploymentSteps"),
            Canonical("GET", "api/v2/deployment-processes/{processId}/steps/{id}", typeof(GetDeploymentStepRequest), "DeploymentStep_GetProcessStep"),
            Canonical("PUT", "api/v2/runbooks/{id}", typeof(UpdateRunbookCommand), "Runbook_Update"),
            Canonical("DELETE", "api/v2/runbooks/{id}", typeof(DeleteRunbookCommand), "Runbook_Delete"),
            Canonical("GET", "api/v2/runbooks/{id}", typeof(GetRunbookRequest), "Runbook_GetDetail"),
            Canonical("PUT", "api/v2/environments/{id}", typeof(UpdateEnvironmentCommand), "Environment_Update"),
            Canonical("GET", "api/v2/environments/{id}", typeof(GetEnvironmentRequest), "Environment_Get"));

        return (new CanonicalOperations(provider, new OperationMessages(catalog)), catalog);
    }

    private static OperationBinder BuildBinder()
    {
        var (operations, catalog) = RouteTable();
        return new OperationBinder(operations, catalog);
    }

    private static OperationCatalog BuildCatalog()
    {
        var (operations, catalog) = RouteTable();
        return new OperationCatalog(operations, catalog, new DeclaredPlannableOperations(), OpenApiSchemaFlattenerTests.Generator());
    }

    private static Microsoft.AspNetCore.Mvc.ApiExplorer.ApiDescription Canonical(string method, string path, Type message, string operationId) =>
        FakeApiDescriptions.Of(method, path, message, "Action", new CanonicalRouteMetadata(operationId));
}
