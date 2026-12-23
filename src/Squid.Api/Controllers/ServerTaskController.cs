using Squid.Api.LiveEvents;
using Squid.Api.Routing;
using Squid.Core.Services.Deployments.ServerTask.Exceptions;
using Squid.Core.Services.LiveEvents;
using Squid.Message.Commands.Deployments.ServerTask;
using Squid.Message.Models.Deployments.ServerTask;
using Squid.Message.Models.LiveEvents;
using Squid.Message.Requests.Deployments.ServerTask;

namespace Squid.Api.Controllers;

[ApiController]
[Route("api/tasks")]
[CanonicalRoutes("2026-12-01")]
public class ServerTaskController : ControllerBase
{
    private readonly IMediator _mediator;
    private readonly ILiveStreams _live;

    public ServerTaskController(IMediator mediator, ILiveStreams live)
    {
        _mediator = mediator;
        _live = live;
    }

    [HttpGet]
    [SucceededBy(nameof(ListTasksAsync))]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetServerTaskListResponse))]
    public async Task<IActionResult> GetTaskListAsync([FromQuery] GetServerTaskListRequest request)
    {
        var response = await _mediator.RequestAsync<GetServerTaskListRequest, GetServerTaskListResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [CanonicalRoute("GET", "")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ListServerTasksResponse))]
    public async Task<IActionResult> ListTasksAsync([FromQuery] ListServerTasksRequest request)
    {
        var response = await _mediator.RequestAsync<ListServerTasksRequest, ListServerTasksResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("{taskId:int}")]
    [CanonicalRoute("GET", "{taskId:int}", NotFoundWhenNull = true)]
    [BindsAsMessage]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetServerTaskResponse))]
    public async Task<IActionResult> GetTaskAsync(int taskId)
    {
        var response = await _mediator.RequestAsync<GetServerTaskRequest, GetServerTaskResponse>(
            new GetServerTaskRequest { TaskId = taskId }).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("{taskId:int}/details")]
    [CanonicalRoute("GET", "{taskId:int}/details")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetServerTaskDetailsResponse))]
    public async Task<IActionResult> GetTaskDetailsAsync(int taskId, [FromQuery] bool? verbose = null, [FromQuery] int? tail = null)
    {
        var request = new GetServerTaskDetailsRequest
        {
            TaskId = taskId,
            Verbose = verbose,
            Tail = tail
        };

        var response = await _mediator
            .RequestAsync<GetServerTaskDetailsRequest, GetServerTaskDetailsResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("{taskId:int}/logs")]
    [CanonicalRoute("GET", "{taskId:int}/logs")]
    [BindsAsMessage]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetServerTaskLogsResponse))]
    public async Task<IActionResult> GetTaskLogsAsync(int taskId, [FromQuery] long? afterSequenceNumber = null, [FromQuery] int? take = null)
    {
        var request = new GetServerTaskLogsRequest
        {
            TaskId = taskId,
            AfterSequenceNumber = afterSequenceNumber,
            Take = take
        };

        var response = await _mediator.RequestAsync<GetServerTaskLogsRequest, GetServerTaskLogsResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    // A bounded long poll (at most 25 seconds): answers once the task has new log lines or changed state; the request's abort ends the wait.
    [CanonicalRoute("GET", "{taskId:int}/progress", NotFoundWhenNull = true)]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(WaitServerTaskProgressResponse))]
    public async Task<IActionResult> WaitTaskProgressAsync([FromQuery] WaitServerTaskProgressRequest request, CancellationToken cancellationToken)
    {
        var response = await _mediator.RequestAsync<WaitServerTaskProgressRequest, WaitServerTaskProgressResponse>(request, cancellationToken).ConfigureAwait(false);

        return Ok(response);
    }

    /// <summary>
    /// The task as it happens, as server-sent events: first a snapshot, then every change, until it is finished. Each event's <c>data</c> has the parts that changed; its <c>id</c> is your cursor: open the stream again with it as
    /// <c>after</c> and nothing is lost or repeated. An <c>ended</c> event says why a stream closed before the task was done. For whoever may read the task.
    /// </summary>
    [CanonicalRoute("GET", "{taskId:int}/events")]
    [Produces(ServerSentEvents.ContentType)]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ServerTaskLiveUpdateDto))]
    public Task GetTaskEventsAsync([FromRoute] int taskId, [FromQuery] LiveStreamQuery query) => _live.AnswerAsync(HttpContext, LiveTopic.ServerTask(taskId), query, (mediator, ct) => ReadTaskAsync(mediator, taskId, ct));

    private static async Task ReadTaskAsync(IMediator mediator, int taskId, CancellationToken ct)
    {
        var response = await mediator.RequestAsync<GetServerTaskRequest, GetServerTaskResponse>(new GetServerTaskRequest { TaskId = taskId }, ct).ConfigureAwait(false);

        if (response.Data == null)
            throw new ServerTaskNotFoundException(taskId);
    }

    [HttpGet("{taskId:int}/nodes/{nodeId:long}/logs")]
    [CanonicalRoute("GET", "{taskId:int}/nodes/{nodeId:long}/logs")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetServerTaskNodeLogsResponse))]
    public async Task<IActionResult> GetTaskNodeLogsAsync(int taskId, long nodeId, [FromQuery] long? afterSequenceNumber = null, [FromQuery] int? take = null)
    {
        var request = new GetServerTaskNodeLogsRequest
        {
            TaskId = taskId,
            NodeId = nodeId,
            AfterSequenceNumber = afterSequenceNumber,
            Take = take
        };

        var response = await _mediator
            .RequestAsync<GetServerTaskNodeLogsRequest, GetServerTaskNodeLogsResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("{taskId:int}/cancel")]
    [CanonicalRoute("POST", "{taskId:int}/cancellation")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CancelServerTaskResponse))]
    public async Task<IActionResult> CancelTaskAsync(int taskId)
    {
        var response = await _mediator.SendAsync<CancelServerTaskCommand, CancelServerTaskResponse>(
            new CancelServerTaskCommand { TaskId = taskId }).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("{taskId:int}/force-cancel")]
    [CanonicalRoute("POST", "{taskId:int}/forced-cancellation")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ForceCancelServerTaskResponse))]
    public async Task<IActionResult> ForceCancelTaskAsync(int taskId)
    {
        var response = await _mediator.SendAsync<ForceCancelServerTaskCommand, ForceCancelServerTaskResponse>(
            new ForceCancelServerTaskCommand { TaskId = taskId }).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("{taskId:int}/resume")]
    [CanonicalRoute("POST", "{taskId:int}/resumption")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ResumeServerTaskResponse))]
    public async Task<IActionResult> ResumeTaskAsync(int taskId)
    {
        var response = await _mediator.SendAsync<ResumeServerTaskCommand, ResumeServerTaskResponse>(
            new ResumeServerTaskCommand { TaskId = taskId }).ConfigureAwait(false);

        return Ok(response);
    }
}
