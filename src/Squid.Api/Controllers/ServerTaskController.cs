using Squid.Message.Commands.Deployments.ServerTask;
using Squid.Message.Requests.Deployments.ServerTask;

namespace Squid.Api.Controllers;

[ApiController]
[Route("api/tasks")]
public class ServerTaskController : ControllerBase
{
    private readonly IMediator _mediator;

    public ServerTaskController(IMediator mediator)
    {
        _mediator = mediator;
    }

    [HttpGet]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetServerTaskListResponse))]
    public async Task<IActionResult> GetTaskListAsync([FromQuery] GetServerTaskListRequest request, [FromQuery] int? spaceId = null)
    {
        request.SpaceId = spaceId;

        var response = await _mediator.RequestAsync<GetServerTaskListRequest, GetServerTaskListResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("{taskId:int}")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetServerTaskResponse))]
    public async Task<IActionResult> GetTaskAsync(int taskId, [FromQuery] int? spaceId = null)
    {
        var response = await _mediator.RequestAsync<GetServerTaskRequest, GetServerTaskResponse>(
            new GetServerTaskRequest { TaskId = taskId, SpaceId = spaceId }).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("{taskId:int}/details")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetServerTaskDetailsResponse))]
    public async Task<IActionResult> GetTaskDetailsAsync(int taskId, [FromQuery] bool? verbose = null, [FromQuery] int? tail = null, [FromQuery] int? spaceId = null)
    {
        var request = new GetServerTaskDetailsRequest
        {
            TaskId = taskId,
            Verbose = verbose,
            Tail = tail,
            SpaceId = spaceId
        };

        var response = await _mediator
            .RequestAsync<GetServerTaskDetailsRequest, GetServerTaskDetailsResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("{taskId:int}/logs")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetServerTaskLogsResponse))]
    public async Task<IActionResult> GetTaskLogsAsync(int taskId, [FromQuery] long? afterSequenceNumber = null, [FromQuery] int? take = null, [FromQuery] int? spaceId = null)
    {
        var request = new GetServerTaskLogsRequest
        {
            TaskId = taskId,
            AfterSequenceNumber = afterSequenceNumber,
            Take = take,
            SpaceId = spaceId
        };

        var response = await _mediator.RequestAsync<GetServerTaskLogsRequest, GetServerTaskLogsResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpGet("{taskId:int}/nodes/{nodeId:long}/logs")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(GetServerTaskNodeLogsResponse))]
    public async Task<IActionResult> GetTaskNodeLogsAsync(int taskId, long nodeId, [FromQuery] long? afterSequenceNumber = null, [FromQuery] int? take = null, [FromQuery] int? spaceId = null)
    {
        var request = new GetServerTaskNodeLogsRequest
        {
            TaskId = taskId,
            NodeId = nodeId,
            AfterSequenceNumber = afterSequenceNumber,
            Take = take,
            SpaceId = spaceId
        };

        var response = await _mediator
            .RequestAsync<GetServerTaskNodeLogsRequest, GetServerTaskNodeLogsResponse>(request).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("{taskId:int}/cancel")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(CancelServerTaskResponse))]
    public async Task<IActionResult> CancelTaskAsync(int taskId, [FromQuery] int? spaceId = null)
    {
        var response = await _mediator.SendAsync<CancelServerTaskCommand, CancelServerTaskResponse>(
            new CancelServerTaskCommand { TaskId = taskId, SpaceId = spaceId }).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("{taskId:int}/force-cancel")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ForceCancelServerTaskResponse))]
    public async Task<IActionResult> ForceCancelTaskAsync(int taskId, [FromQuery] int? spaceId = null)
    {
        var response = await _mediator.SendAsync<ForceCancelServerTaskCommand, ForceCancelServerTaskResponse>(
            new ForceCancelServerTaskCommand { TaskId = taskId, SpaceId = spaceId }).ConfigureAwait(false);

        return Ok(response);
    }

    [HttpPost("{taskId:int}/resume")]
    [ProducesResponseType(StatusCodes.Status200OK, Type = typeof(ResumeServerTaskResponse))]
    public async Task<IActionResult> ResumeTaskAsync(int taskId, [FromQuery] int? spaceId = null)
    {
        var response = await _mediator.SendAsync<ResumeServerTaskCommand, ResumeServerTaskResponse>(
            new ResumeServerTaskCommand { TaskId = taskId, SpaceId = spaceId }).ConfigureAwait(false);

        return Ok(response);
    }
}
