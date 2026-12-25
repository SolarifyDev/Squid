using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using Squid.Api.Errors;
using Squid.Api.PackageUploads;
using Squid.Core.Services.Assistant.Runners;
using Squid.Core.Services.Assistant.Runners.Exceptions;
using Squid.Message.Models.Assistant.Runners;

namespace Squid.Api.Authentication.AssistantRunner;

/// <summary>
/// Authenticates a paired computer's token in <c>X-Squid-Runner-Token</c>. Only the runner protocol (<c>assistant-runners/me/**</c>) names this scheme; it is never in the default or fallback policy, so the token authenticates nothing else, and its identity
/// is neither a user, an API key nor a session. A token that is unknown is answered 401 <c>RunnerTokenInvalid</c>, a removed computer's 401 <c>RunnerRevoked</c>, in the error envelope.
/// </summary>
public sealed class AssistantRunnerTokenAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, IAssistantRunnerService runners) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var token = Request.Headers[AssistantRunnerProtocol.RunnerTokenHeader].ToString();

        if (string.IsNullOrEmpty(token)) return AuthenticateResult.NoResult();

        try
        {
            var runner = await runners.AuthenticateAsync(token, Context.RequestAborted).ConfigureAwait(false);

            return AuthenticateResult.Success(new AuthenticationTicket(AssistantRunnerClaims.ForRunner(runner), Scheme.Name));
        }
        catch (Exception ex) when (ex is RunnerTokenInvalidException or RunnerRevokedException)
        {
            return AuthenticateResult.Fail(ex);
        }
    }

    protected override async Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        var result = await HandleAuthenticateOnceSafeAsync().ConfigureAwait(false);
        var error = SquidErrorResponses.From(result.Failure as RunnerRevokedException ?? (Exception)new RunnerTokenInvalidException());

        Response.StatusCode = StatusCodes.Status401Unauthorized;
        Response.Headers.Append(HeaderNames.WWWAuthenticate, $"{Scheme.Name} error=\"invalid_token\"");

        await Response.WriteAsJsonAsync(error, PackageUploadEndpointJson.Options).ConfigureAwait(false);
    }
}
