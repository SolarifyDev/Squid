using System.Linq;
using System.Text.Json;
using Mediator.Net;
using Mediator.Net.Context;
using Mediator.Net.Contracts;
using Squid.Api.AiAgents;
using Squid.Api.Mcp;
using Squid.Api.OpenApi;
using Squid.Api.Plans;
using Squid.Api.Routing;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Plans;
using Squid.Core.Settings.Mcp;
using Squid.Core.Settings.Secrets;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Squid.Core.Settings.Authentication;
using Squid.Message.Commands.Deployments.Deployment;
using Squid.Message.Commands.Deployments.Environment;
using Squid.Message.Commands.Deployments.Project;
using Squid.Message.Commands.Deployments.Release;
using Squid.Message.Commands.Plans;
using Squid.Message.Commands.ProjectTriggers;
using Squid.Message.Enums.Events;
using Squid.Message.Models.Events;
using Squid.Message.Requests.Plans;
using Squid.Message.Models.AiAgents;
using Squid.Message.Requests.AiAgents;
using Squid.Message.Requests.Deployments.ActionTypes;
using Squid.Message.Requests.ResourceTypes;
using Squid.Message.Requests.Deployments.Environment;
using Squid.Message.Requests.Deployments.Project;
using Squid.Message.Requests.Deployments.ServerTask;
using Squid.Message.Requests.Machines;
using Squid.Message.Requests.ProjectTriggers;
using Squid.Message.Response;
using Squid.UnitTests.OpenApi;

namespace Squid.UnitTests.Mcp;

/// <summary>
/// The MCP tools over a hand-built canonical route table that binds every tool's message (plus one command), with a Mediator that records what
/// it was sent and an agent call context that records what was submitted, so the invoker runs its real pipeline without hosting the API.
/// </summary>
public sealed class McpTestHost
{
    public McpTestHost(McpSetting setting = null, IReadOnlyList<McpToolDefinition> definitions = null)
    {
        Setting = setting ?? new McpSetting();

        var messages = new MediatorMessageCatalog(Handled);
        var operations = new CanonicalOperations(FakeApiDescriptions.Provider(Routes()), new OperationMessages(messages));
        var catalog = new OperationCatalog(operations, messages, new DeclaredPlannableOperations(), OpenApiSchemaFlattenerTests.Generator());

        Operations = operations;
        AgentCatalog = catalog;
        Catalog = new McpToolCatalog(operations, catalog, Setting, definitions ?? McpTools.All);
        Invoker = new McpToolInvoker(Mediator, CallContext, new OperationBinder(operations, messages), Catalog, Setting, messages, States, User, Provenance, SecretStates, Slots.Object, SlotSetting, Http);
    }

    public McpSetting Setting { get; }

    public McpToolCatalog Catalog { get; }

    public CanonicalOperations Operations { get; }

    public OperationCatalog AgentCatalog { get; }

    public RecordingMediator Mediator { get; } = new();

    public RecordingCallContext CallContext { get; } = new();

    public McpToolInvoker Invoker { get; }

    public McpRequestStateCodec States { get; } = StatesFor(JwtKey);

    public McpSecretStateCodec SecretStates { get; } = new(JwtKeySetting(JwtKey));

    public Moq.Mock<Squid.Core.Services.Secrets.ISecretSlotService> Slots { get; } = new();

    public SecretSlotSetting SlotSetting { get; } = new();

    public HttpContextAccessor Http { get; } = new() { HttpContext = new DefaultHttpContext { Request = { Scheme = "https", Host = new HostString("squid.example") }, Connection = { RemoteIpAddress = System.Net.IPAddress.Loopback } } };

    public TestUser User { get; } = new() { Id = 7 };

    public TestProvenance Provenance { get; } = new() { Current = new RequestProvenance(EventIdentityEstablishedWith.ApiKey, 12, null) };

    public const string JwtKey = "mcp-unit-test-jwt-key";

    public Task<ModelContextProtocol.Protocol.CallToolResult> CallAsync(string tool, object arguments = null) => CallAsync(tool, new McpToolRequest(Arguments(arguments)));

    public Task<ModelContextProtocol.Protocol.CallToolResult> CallAsync(string tool, McpToolRequest request) => Invoker.InvokeAsync(Catalog.Find(tool), request, CancellationToken.None);

    public static McpRequestStateCodec StatesFor(string jwtKey) => new(JwtKeySetting(jwtKey));

    public static JwtSymmetricKeySetting JwtKeySetting(string jwtKey) => new(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Authentication:Jwt:SymmetricKey"] = jwtKey }).Build());

    public static IDictionary<string, JsonElement> Arguments(object arguments) => arguments == null ? null : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(arguments));

    private static readonly (Type, Type)[] Handled =
    [
        (typeof(GetAgentContextRequest), typeof(GetAgentContextResponse)),
        (typeof(SearchOperationsRequest), typeof(SearchOperationsResponse)),
        (typeof(DescribeOperationRequest), typeof(DescribeOperationResponse)),
        (typeof(ListProjectsRequest), typeof(ListProjectsResponse)),
        (typeof(ListEnvironmentsRequest), typeof(ListEnvironmentsResponse)),
        (typeof(Squid.Message.Requests.Deployments.Release.ListReleasesRequest), typeof(Squid.Message.Requests.Deployments.Release.ListReleasesResponse)),
        (typeof(ListMachinesRequest), typeof(ListMachinesResponse)),
        (typeof(GetServerTaskRequest), typeof(GetServerTaskResponse)),
        (typeof(GetServerTaskLogsRequest), typeof(GetServerTaskLogsResponse)),
        (typeof(WaitServerTaskProgressRequest), typeof(WaitServerTaskProgressResponse)),
        (typeof(Squid.Message.Requests.OctopusImport.WaitOctopusImportRequest), typeof(Squid.Message.Requests.OctopusImport.WaitOctopusImportResponse)),
        (typeof(Squid.Message.Requests.Machines.WaitMachineUpgradeRequest), typeof(Squid.Message.Requests.Machines.WaitMachineUpgradeResponse)),
        (typeof(Squid.Message.Requests.Deployments.Interruption.ListTaskInterruptionsRequest), typeof(Squid.Message.Requests.Deployments.Interruption.ListTaskInterruptionsResponse)),
        (typeof(ListActionTypesRequest), typeof(ListActionTypesResponse)),
        (typeof(GetActionTypeRequest), typeof(GetActionTypeResponse)),
        (typeof(GetResourceTypesRequest), typeof(GetResourceTypesResponse)),
        (typeof(UpdateEnvironmentCommand), typeof(UpdateEnvironmentResponse)),
        (typeof(CreatePlanRequest), typeof(CreatePlanResponse)),
        (typeof(ApplyPlanCommand), typeof(ApplyPlanResponse)),
        (typeof(CreateProjectCommand), typeof(CreateProjectResponse)),
        (typeof(CreateReleaseCommand), typeof(CreateReleaseResponse)),
        (typeof(CreateDeploymentCommand), typeof(CreateDeploymentResponse)),
        (typeof(Squid.Message.Commands.BuiltInPackages.CreatePackageUploadTicketCommand), typeof(Squid.Message.Commands.BuiltInPackages.CreatePackageUploadTicketResponse)),
        (typeof(Squid.Message.Commands.Apps.CreateAppUploadTicketCommand), typeof(Squid.Message.Commands.Apps.CreateAppUploadTicketResponse)),
        (typeof(Squid.Message.Requests.BuiltInPackages.WaitPackageUploadRequest), typeof(Squid.Message.Requests.BuiltInPackages.WaitPackageUploadResponse)),
        (typeof(Squid.Message.Requests.Publishing.GetRecipeRecommendationsRequest), typeof(Squid.Message.Requests.Publishing.GetRecipeRecommendationsResponse)),
        (typeof(Squid.Message.Commands.Publishing.PublishPackageCommand), typeof(Squid.Message.Commands.Publishing.PublishPackageResponse)),
        (typeof(Squid.Message.Commands.Machine.CreateTargetEnrollmentTicketCommand), typeof(Squid.Message.Commands.Machine.CreateTargetEnrollmentTicketResponse)),
        (typeof(CreateProjectTriggerCommand), typeof(CreateProjectTriggerResponse)),
        (typeof(GetProjectTriggersRequest), typeof(GetProjectTriggersResponse)),
        (typeof(ListProjectTriggerTypesRequest), typeof(ListProjectTriggerTypesResponse)),
        (typeof(GetProjectTriggerTypeRequest), typeof(GetProjectTriggerTypeResponse))
    ];

    private static Microsoft.AspNetCore.Mvc.ApiExplorer.ApiDescription[] Routes() =>
    [
        Canonical("GET", "api/v2/agents/context", typeof(GetAgentContextRequest), "Agent_GetAgentContext"),
        Canonical("GET", "api/v2/agents/operations", typeof(SearchOperationsRequest), "Agent_SearchOperations"),
        Canonical("GET", "api/v2/agents/operations/{operationId}", typeof(DescribeOperationRequest), "Agent_DescribeOperation"),
        Canonical("GET", "api/v2/projects", typeof(ListProjectsRequest), "Project_ListProjects"),
        Canonical("GET", "api/v2/environments", typeof(ListEnvironmentsRequest), "Environment_ListEnvironments"),
        Canonical("GET", "api/v2/releases", typeof(Squid.Message.Requests.Deployments.Release.ListReleasesRequest), "Release_ListReleases"),
        Canonical("GET", "api/v2/machines", typeof(ListMachinesRequest), "Machine_ListMachines"),
        Canonical("GET", "api/v2/server-tasks/{taskId}", typeof(GetServerTaskRequest), "ServerTask_GetTask"),
        Canonical("GET", "api/v2/server-tasks/{taskId}/logs", typeof(GetServerTaskLogsRequest), "ServerTask_GetTaskLogs"),
        Canonical("GET", "api/v2/server-tasks/{taskId}/progress", typeof(WaitServerTaskProgressRequest), "ServerTask_WaitTaskProgress"),
        Canonical("GET", "api/v2/octopus-imports/{sessionId}/wait", typeof(Squid.Message.Requests.OctopusImport.WaitOctopusImportRequest), "OctopusImport_WaitOctopusImport"),
        Canonical("GET", "api/v2/machines/{machineId}/upgrade-wait", typeof(Squid.Message.Requests.Machines.WaitMachineUpgradeRequest), "Machine_WaitUpgrade"),
        Canonical("GET", "api/v2/tasks/{taskId}/interruptions", typeof(Squid.Message.Requests.Deployments.Interruption.ListTaskInterruptionsRequest), "Interruption_ListTaskInterruptions"),
        Canonical("GET", "api/v2/action-types", typeof(ListActionTypesRequest), "ActionType_ListActionTypes"),
        Canonical("GET", "api/v2/action-types/{type}", typeof(GetActionTypeRequest), "ActionType_GetActionType"),
        Canonical("GET", "api/v2/resource-types/{kind}", typeof(GetResourceTypesRequest), "ResourceType_GetResourceTypes"),
        Canonical("PUT", "api/v2/environments/{id}", typeof(UpdateEnvironmentCommand), "Environment_UpdateEnvironment"),
        Canonical("POST", "api/v2/plans", typeof(CreatePlanRequest), "Plan_CreatePlan"),
        Canonical("POST", "api/v2/plans/apply", typeof(ApplyPlanCommand), "Plan_ApplyPlan"),
        Canonical("POST", "api/v2/projects", typeof(CreateProjectCommand), "Project_CreateProject"),
        Canonical("POST", "api/v2/releases", typeof(CreateReleaseCommand), "Release_CreateRelease"),
        Canonical("POST", "api/v2/deployments", typeof(CreateDeploymentCommand), "Deployment_CreateDeployment"),
        Canonical("POST", "api/v2/packages/{packageId}/upload-tickets", typeof(Squid.Message.Commands.BuiltInPackages.CreatePackageUploadTicketCommand), "BuiltInPackage_CreatePackageUploadTicket"),
        Canonical("POST", "api/v2/apps/{projectId}/upload-tickets", typeof(Squid.Message.Commands.Apps.CreateAppUploadTicketCommand), "App_CreateAppUploadTicket"),
        Canonical("GET", "api/v2/package-upload-tickets/{ticketId}/progress", typeof(Squid.Message.Requests.BuiltInPackages.WaitPackageUploadRequest), "PackageUploadTicket_WaitPackageUpload"),
        Canonical("GET", "api/v2/packages/{packageId}/versions/{version}/recipe-recommendations", typeof(Squid.Message.Requests.Publishing.GetRecipeRecommendationsRequest), "BuiltInPackage_GetRecipeRecommendations"),
        Canonical("POST", "api/v2/packages/{packageId}/versions/{version}/publications", typeof(Squid.Message.Commands.Publishing.PublishPackageCommand), "BuiltInPackage_PublishPackage"),
        Canonical("POST", "api/v2/machines/enrollment-tickets", typeof(Squid.Message.Commands.Machine.CreateTargetEnrollmentTicketCommand), "Machine_CreateTargetEnrollmentTicket"),
        Canonical("POST", "api/v2/project-triggers", typeof(CreateProjectTriggerCommand), "ProjectTrigger_CreateProjectTrigger"),
        Canonical("GET", "api/v2/project-triggers", typeof(GetProjectTriggersRequest), "ProjectTrigger_GetProjectTriggers"),
        Canonical("GET", "api/v2/project-trigger-types", typeof(ListProjectTriggerTypesRequest), "ProjectTriggerType_ListProjectTriggerTypes"),
        Canonical("GET", "api/v2/project-trigger-types/{triggerType}/{actionType}", typeof(GetProjectTriggerTypeRequest), "ProjectTriggerType_GetProjectTriggerType")
    ];

    private static Microsoft.AspNetCore.Mvc.ApiExplorer.ApiDescription Canonical(string method, string path, Type message, string operationId) => FakeApiDescriptions.Of(method, path, message, "List", new CanonicalRouteMetadata(operationId));
}

/// <summary>Records every message sent and answers each with a successful response of the handler's type (data from <see cref="Answer"/>, else a new instance).</summary>
public sealed class RecordingMediator : IMediator
{
    public List<object> Sent { get; } = [];

    public Func<object, object> Answer { get; set; } = _ => null;

    public Exception Throw { get; set; }

    public bool WithoutData { get; set; }

    public Action<object> OnSend { get; set; }

    public Task<TResponse> RequestAsync<TRequest, TResponse>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest where TResponse : IResponse => Respond<TResponse>(request);

    public Task<TResponse> SendAsync<TMessage, TResponse>(TMessage cmd, CancellationToken cancellationToken = default) where TMessage : ICommand where TResponse : IResponse => Respond<TResponse>(cmd);

    public Task SendAsync<TMessage>(TMessage cmd, CancellationToken cancellationToken = default) where TMessage : ICommand => Respond<SquidResponse>(cmd);

    public Task SendAsync<TMessage>(IReceiveContext<TMessage> receiveContext, CancellationToken cancellationToken = default) where TMessage : ICommand => throw new NotSupportedException();

    public Task PublishAsync<TMessage>(TMessage evt, CancellationToken cancellationToken = default) where TMessage : IEvent => throw new NotSupportedException();

    public Task PublishAsync<TMessage>(IReceiveContext<TMessage> receiveContext, CancellationToken cancellationToken = default) where TMessage : IEvent => throw new NotSupportedException();

    public Task<TResponse> RequestAsync<TRequest, TResponse>(IReceiveContext<TRequest> receiveContext, CancellationToken cancellationToken = default) where TRequest : IRequest where TResponse : IResponse => throw new NotSupportedException();

    public IAsyncEnumerable<TResponse> CreateStream<TRequest, TResponse>(IReceiveContext<TRequest> receiveContext, CancellationToken cancellationToken = default) where TRequest : IMessage where TResponse : IResponse => throw new NotSupportedException();

    public IAsyncEnumerable<TResponse> CreateStream<TRequest, TResponse>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IMessage where TResponse : IResponse => throw new NotSupportedException();

    public void Dispose()
    {
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private Task<TResponse> Respond<TResponse>(object message)
    {
        Sent.Add(message);
        OnSend?.Invoke(message);

        if (Throw != null) return Task.FromException<TResponse>(Throw);

        var response = Activator.CreateInstance<TResponse>();
        var data = response.GetType().GetProperty("Data");

        if (!WithoutData) data?.SetValue(response, Answer(message) ?? (data.PropertyType.GetConstructor(Type.EmptyTypes) != null ? Activator.CreateInstance(data.PropertyType) : null));

        return Task.FromResult(response);
    }
}

/// <summary>Records which messages were declared submitted (with the credentials each was declared with), and which are still declared (submitted and not yet exited).</summary>
public sealed class RecordingCallContext : IAgentCallContext
{
    public List<object> Submitted { get; } = [];

    public HashSet<object> Declared { get; } = new(ReferenceEqualityComparer.Instance);

    public Dictionary<object, AgentCallCredentials> DeclaredCredentials { get; } = new(ReferenceEqualityComparer.Instance);

    public AgentCallCredentials Credentials => null;

    public void Submit(object message, AgentCallCredentials credentials = null)
    {
        Submitted.Add(message);
        Declared.Add(message);
        DeclaredCredentials[message] = credentials;
    }

    public AgentCallCredentials CredentialsFor(object message) => null;

    public bool Enter(object message) => true;

    public bool IsSubmitted(object message) => true;

    public void Exit(object message) => Declared.Remove(message);

    public void MarkReplayed(object message)
    {
    }
}

public sealed class TestUser : Squid.Core.Services.Identity.ICurrentUser
{
    public int? Id { get; set; }

    public string Name => "mcp-unit";

    public bool IsInternal => false;
}

public sealed class TestProvenance : Squid.Core.Services.Identity.IRequestProvenanceAccessor
{
    public RequestProvenance Current { get; set; }
}
