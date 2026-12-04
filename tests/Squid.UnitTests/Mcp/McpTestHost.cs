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
using Squid.Message.Commands.Deployments.Environment;
using Squid.Message.Models.AiAgents;
using Squid.Message.Requests.AiAgents;
using Squid.Message.Requests.Deployments.Environment;
using Squid.Message.Requests.Deployments.Project;
using Squid.Message.Requests.Deployments.ServerTask;
using Squid.Message.Requests.Machines;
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
        Invoker = new McpToolInvoker(Mediator, CallContext, new OperationBinder(operations, messages), Catalog, Setting);
    }

    public McpSetting Setting { get; }

    public McpToolCatalog Catalog { get; }

    public CanonicalOperations Operations { get; }

    public OperationCatalog AgentCatalog { get; }

    public RecordingMediator Mediator { get; } = new();

    public RecordingCallContext CallContext { get; } = new();

    public McpToolInvoker Invoker { get; }

    public Task<ModelContextProtocol.Protocol.CallToolResult> CallAsync(string tool, object arguments = null) => Invoker.InvokeAsync(Catalog.Find(tool), Arguments(arguments), CancellationToken.None);

    public static IDictionary<string, JsonElement> Arguments(object arguments) => arguments == null ? null : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(arguments));

    private static readonly (Type, Type)[] Handled =
    [
        (typeof(GetAgentContextRequest), typeof(GetAgentContextResponse)),
        (typeof(SearchOperationsRequest), typeof(SearchOperationsResponse)),
        (typeof(DescribeOperationRequest), typeof(DescribeOperationResponse)),
        (typeof(ListProjectsRequest), typeof(ListProjectsResponse)),
        (typeof(ListEnvironmentsRequest), typeof(ListEnvironmentsResponse)),
        (typeof(ListMachinesRequest), typeof(ListMachinesResponse)),
        (typeof(GetServerTaskRequest), typeof(GetServerTaskResponse)),
        (typeof(GetServerTaskLogsRequest), typeof(GetServerTaskLogsResponse)),
        (typeof(UpdateEnvironmentCommand), typeof(UpdateEnvironmentResponse))
    ];

    private static Microsoft.AspNetCore.Mvc.ApiExplorer.ApiDescription[] Routes() =>
    [
        Canonical("GET", "api/v2/agents/context", typeof(GetAgentContextRequest), "Agent_GetAgentContext"),
        Canonical("GET", "api/v2/agents/operations", typeof(SearchOperationsRequest), "Agent_SearchOperations"),
        Canonical("GET", "api/v2/agents/operations/{operationId}", typeof(DescribeOperationRequest), "Agent_DescribeOperation"),
        Canonical("GET", "api/v2/projects", typeof(ListProjectsRequest), "Project_ListProjects"),
        Canonical("GET", "api/v2/environments", typeof(ListEnvironmentsRequest), "Environment_ListEnvironments"),
        Canonical("GET", "api/v2/machines", typeof(ListMachinesRequest), "Machine_ListMachines"),
        Canonical("GET", "api/v2/server-tasks/{taskId}", typeof(GetServerTaskRequest), "ServerTask_GetTask"),
        Canonical("GET", "api/v2/server-tasks/{taskId}/logs", typeof(GetServerTaskLogsRequest), "ServerTask_GetTaskLogs"),
        Canonical("PUT", "api/v2/environments/{id}", typeof(UpdateEnvironmentCommand), "Environment_UpdateEnvironment")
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

/// <summary>Records which messages were declared submitted, and which are still declared (submitted and not yet exited).</summary>
public sealed class RecordingCallContext : IAgentCallContext
{
    public List<object> Submitted { get; } = [];

    public HashSet<object> Declared { get; } = new(ReferenceEqualityComparer.Instance);

    public AgentCallCredentials Credentials => null;

    public void Submit(object message, AgentCallCredentials credentials = null)
    {
        Submitted.Add(message);
        Declared.Add(message);
    }

    public AgentCallCredentials CredentialsFor(object message) => null;

    public bool Enter(object message) => true;

    public void Exit(object message) => Declared.Remove(message);

    public void MarkReplayed(object message)
    {
    }
}
