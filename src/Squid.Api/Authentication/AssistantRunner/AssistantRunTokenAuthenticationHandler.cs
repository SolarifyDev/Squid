using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Squid.Api.Assistant.Runs;
using Squid.Api.Assistant.Runs.Exceptions;
using Squid.Api.Errors;
using Squid.Api.PackageUploads;
using Squid.Core.Services.Assistant.Runners;
using Squid.Core.Services.Assistant.Runners.Exceptions;
using Squid.Core.Services.Assistant.Runs;
using Squid.Message.Models.Assistant;
using Squid.Message.Models.Assistant.Runners;

namespace Squid.Api.Authentication.AssistantRunner;

/// <summary>
/// Authenticates the token a harness calls <c>/mcp</c> with, in <c>X-Squid-Run-Token</c>, while its attempt holds the run: the token is the one stored for the run's current attempt (a later attempt, a finished run or a paused one has another or none), the
/// lease has not run out, the computer was not removed, and the run is still allowed to work (the same questions the run asks before every step: the owner is still an active member of the space, the space still allows AI agents, "My computer" is still on).
/// Only <c>/mcp</c> names this scheme; it is never in the default or fallback policy. Everything it knows comes from the server's own record, never from the token's text.
/// </summary>
public sealed class AssistantRunTokenAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, IAssistantLocalRunStore runs, IAssistantRunGate gate) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = Request.Headers[AssistantRunnerProtocol.RunTokenHeader].ToString();

        if (string.IsNullOrEmpty(token)) return AuthenticateResult.NoResult();

        try
        {
            var run = await FindRunAsync(token).ConfigureAwait(false);

            await EnsureStillAllowedAsync(run).ConfigureAwait(false);

            return AuthenticateResult.Success(new AuthenticationTicket(AssistantRunnerClaims.ForRun(run), Scheme.Name));
        }
        catch (AssistantRunTokenInvalidException ex)
        {
            return AuthenticateResult.Fail(ex);
        }
    }

    private async Task<AssistantRunIdentity> FindRunAsync(string token)
    {
        if (!AssistantRunnerCredentials.LooksLikeRunToken(token)) throw new AssistantRunTokenInvalidException();

        return await runs.FindByRunTokenHashAsync(AssistantRunnerCredentials.Hash(token), Context.RequestAborted).ConfigureAwait(false) ?? throw new AssistantRunTokenInvalidException();
    }

    // Asked again at every call: the run can outlive the reasons it was allowed. What no longer holds ends the token, not only the call.
    private async Task EnsureStillAllowedAsync(AssistantRunIdentity run)
    {
        var owner = new RunOwner(run.UserId, run.SpaceId, string.Empty) { Engine = AssistantEngineKinds.Local, RunnerId = run.RunnerId, Harness = run.Harness };

        try
        {
            await gate.EnsureLocalAllowedAsync(owner, Context.RequestAborted).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is AssistantRunUnavailableException or AssistantRunRunnerRevokedException)
        {
            throw new AssistantRunTokenInvalidException();
        }
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        var error = SquidErrorResponses.From(new AssistantRunTokenInvalidException());

        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.Append(HeaderNames.WWWAuthenticate, $"{Scheme.Name} error=\"invalid_token\"");

        await Response.WriteAsJsonAsync(error, PackageUploadEndpointJson.Options).ConfigureAwait(false);
    }
}
