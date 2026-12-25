using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Squid.Api.Authentication.AssistantRunner;
using Squid.Api.Errors;
using Squid.Api.Mcp;
using Squid.Api.PackageUploads;
using Squid.Core.Services.Assistant.Runners;
using Squid.Core.Services.Assistant.Runners.Exceptions;
using Squid.Message.Constants;
using Squid.Message.Models.Assistant.Runners;
using Squid.Message.Response;

namespace Squid.Api.Assistant.Runners;

/// <summary>
/// The runner protocol: <c>POST /api/v2/assistant-runners</c> (a pairing code for a token; no other credential) and <c>assistant-runners/me/**</c> (the runner token, and only it). Minimal endpoints, outside the Mediator pipe and the agent catalog: a
/// runner is not a user, so nothing here may be sent as one, and no AI agent can find or call these. Every answer is the usual envelope with a real HTTP status. A person's own paired computers (listing, removing, the pairing code) are the controller's.
/// </summary>
public static class AssistantRunnerEndpoints
{
    public const string BasePath = "/api/v2/assistant-runners";

    public const int DefaultWaitSeconds = AssistantRunnerLimits.MaxWaitSeconds;

    public static IEndpointRouteBuilder MapSquidAssistantRunners(this IEndpointRouteBuilder endpoints)
    {
        var runnerOnly = new AuthorizationPolicyBuilder(AuthenticationSchemeConstants.AssistantRunnerTokenScheme).RequireAuthenticatedUser().Build();

        endpoints.MapPost(BasePath, PairAsync).AllowAnonymous().ExcludeFromDescription();

        var me = endpoints.MapGroup($"{BasePath}/me").RequireAuthorization(runnerOnly).ExcludeFromDescription();

        me.MapPut(string.Empty, PresenceAsync);
        me.MapGet("work", WorkAsync);
        me.MapPost("runs/{runId:guid}/text", TextAsync);
        me.MapPost("runs/{runId:guid}/heartbeat", HeartbeatAsync);
        me.MapPost("runs/{runId:guid}/finish", FinishAsync);

        return endpoints;
    }

    private static Task PairAsync(HttpContext context, PairAssistantRunnerBody body, IAssistantRunnerService runners) => AnswerAsync(context, ct => runners.PairAsync(body ?? new PairAssistantRunnerBody(), AddressOf(context), ct));

    private static Task PresenceAsync(HttpContext context, RunnerPresenceBody body, IAssistantRunnerService runners) => AnswerAsync(context, ct => runners.UpdatePresenceAsync(RunnerOf(context), body ?? new RunnerPresenceBody(), ct));

    // A wait ends when the server stops, so a runner polling does not hold the host's shutdown: the request answers "no run" and the runner asks again (of another replica).
    private static async Task WorkAsync(HttpContext context, IAssistantRunnerProtocol protocol, IHostApplicationLifetime lifetime, int? wait = null)
    {
        using var untilStopping = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.ApplicationStopping);

        await AnswerAsync(context, ct => protocol.GetWorkAsync(RunnerOf(context), wait ?? DefaultWaitSeconds, McpUrlOf(context.Request), ct), untilStopping.Token).ConfigureAwait(false);
    }

    private static Task TextAsync(HttpContext context, Guid runId, RunnerTextBody body, IAssistantRunnerProtocol protocol) => AnswerAsync(context, ct => protocol.AppendTextAsync(RunnerOf(context), runId, body ?? new RunnerTextBody(), ct));

    private static Task HeartbeatAsync(HttpContext context, Guid runId, RunnerHeartbeatBody body, IAssistantRunnerProtocol protocol) => AnswerAsync(context, ct => protocol.HeartbeatAsync(RunnerOf(context), runId, body ?? new RunnerHeartbeatBody(), ct));

    private static Task FinishAsync(HttpContext context, Guid runId, RunnerFinishBody body, IAssistantRunnerProtocol protocol) => AnswerAsync(context, ct => protocol.FinishAsync(RunnerOf(context), runId, body ?? new RunnerFinishBody(), ct));

    // The address the runner itself called, never configuration: what its harness is told to call back.
    public static string McpUrlOf(HttpRequest request) => $"{request.Scheme}://{request.Host}{request.PathBase}{McpEndpoint.Path}";

    private static AssistantRunnerIdentity RunnerOf(HttpContext context) => AssistantRunnerClaims.RunnerOf(context.User) ?? throw new RunnerTokenInvalidException();

    private static string AddressOf(HttpContext context) => context.Connection.RemoteIpAddress?.ToString();

    private static Task AnswerAsync<T>(HttpContext context, Func<CancellationToken, Task<T>> work) => AnswerAsync(context, work, context.RequestAborted);

    private static async Task AnswerAsync<T>(HttpContext context, Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        try
        {
            var data = await work(ct).ConfigureAwait(false);

            await WriteAsync(context, StatusCodes.Status200OK, new SquidResponse<T> { Code = System.Net.HttpStatusCode.OK, Msg = "Success", Data = data }).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await WriteErrorAsync(context, ex).ConfigureAwait(false);
        }
    }

    private static async Task WriteErrorAsync(HttpContext context, Exception exception)
    {
        var error = SquidErrorResponses.From(exception);

        if ((int)error.Code >= 500) Log.Error(exception, "A runner protocol call failed");
        else Log.Warning("A runner protocol call was refused: {Kind}", error.ErrorKind);

        if (exception is RunnerPairingRateLimitedException) context.Response.Headers.RetryAfter = ((int)AssistantRunnerLimits.PairingWindow.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);

        await WriteAsync(context, (int)error.Code, error).ConfigureAwait(false);
    }

    private static Task WriteAsync(HttpContext context, int status, SquidResponse response)
    {
        context.Response.StatusCode = status;

        return context.Response.WriteAsJsonAsync(response, response.GetType(), PackageUploadEndpointJson.Options);
    }
}
