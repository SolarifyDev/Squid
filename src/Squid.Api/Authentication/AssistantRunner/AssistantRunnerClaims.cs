using System.Globalization;
using System.Security.Claims;
using Squid.Core.Services.Assistant.Runners;
using Squid.Message.Constants;

namespace Squid.Api.Authentication.AssistantRunner;

/// <summary>
/// The identity of a runner token. It does not carry <c>ClaimTypes.NameIdentifier</c>, so it is never taken for a user by anything that reads the current user, and it is neither a session nor an API key: it is
/// only what the runner protocol reads to know which computer is calling.
/// </summary>
public static class AssistantRunnerClaims
{
    public const string RunnerId = "squid:assistant_runner_id";
    public const string RunnerUserId = "squid:assistant_runner_user_id";
    public const string RunnerName = "squid:assistant_runner_name";

    public static ClaimsPrincipal ForRunner(AssistantRunnerIdentity runner) => new(new ClaimsIdentity(
    [
        new Claim(RunnerId, runner.RunnerId.ToString()),
        new Claim(RunnerUserId, runner.UserId.ToString(CultureInfo.InvariantCulture)),
        new Claim(RunnerName, runner.Name ?? string.Empty)
    ], AuthenticationSchemeConstants.AssistantRunnerTokenScheme));

    /// <summary>The runner a runner token authenticated as; null when the request carries no such identity.</summary>
    public static AssistantRunnerIdentity RunnerOf(ClaimsPrincipal principal)
    {
        var identity = principal?.Identities.FirstOrDefault(i => i is { IsAuthenticated: true } && i.AuthenticationType == AuthenticationSchemeConstants.AssistantRunnerTokenScheme);

        if (identity == null || !Guid.TryParse(identity.FindFirst(RunnerId)?.Value, out var id) || !int.TryParse(identity.FindFirst(RunnerUserId)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var userId)) return null;

        return new AssistantRunnerIdentity(id, userId, identity.FindFirst(RunnerName)?.Value);
    }
}
