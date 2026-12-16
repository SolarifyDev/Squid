using System.Globalization;
using System.Security.Claims;
using Squid.Core.Services.Assistant.Runners;
using Squid.Message.Constants;

namespace Squid.Api.Authentication.AssistantRunner;

/// <summary>
/// The identities of the two runner credentials. Neither carries <c>ClaimTypes.NameIdentifier</c>, so neither is ever taken for a user by anything that reads the current user, and neither is a session or an API key: they are
/// only what the runner protocol and <c>/mcp</c> read to know whose and which run it is.
/// </summary>
public static class AssistantRunnerClaims
{
    public const string RunnerId = "squid:assistant_runner_id";
    public const string RunnerUserId = "squid:assistant_runner_user_id";
    public const string RunnerName = "squid:assistant_runner_name";

    public const string RunId = "squid:assistant_run_id";
    public const string RunConversationId = "squid:assistant_run_conversation_id";
    public const string RunAttempt = "squid:assistant_run_attempt";
    public const string RunUserId = "squid:assistant_run_user_id";
    public const string RunSpaceId = "squid:assistant_run_space_id";
    public const string RunRunnerId = "squid:assistant_run_runner_id";
    public const string RunHarness = "squid:assistant_run_harness";

    public static ClaimsPrincipal ForRunner(AssistantRunnerIdentity runner) => new(new ClaimsIdentity(
    [
        new Claim(RunnerId, runner.RunnerId.ToString()),
        new Claim(RunnerUserId, runner.UserId.ToString(CultureInfo.InvariantCulture)),
        new Claim(RunnerName, runner.Name ?? string.Empty)
    ], AuthenticationSchemeConstants.AssistantRunnerTokenScheme));

    public static ClaimsPrincipal ForRun(AssistantRunIdentity run) => new(new ClaimsIdentity(
    [
        new Claim(RunId, run.RunId.ToString()),
        new Claim(RunConversationId, run.ConversationId.ToString()),
        new Claim(RunAttempt, run.Attempt.ToString(CultureInfo.InvariantCulture)),
        new Claim(RunUserId, run.UserId.ToString(CultureInfo.InvariantCulture)),
        new Claim(RunSpaceId, run.SpaceId.ToString(CultureInfo.InvariantCulture)),
        new Claim(RunRunnerId, run.RunnerId.ToString()),
        new Claim(RunHarness, run.Harness ?? string.Empty)
    ], AuthenticationSchemeConstants.AssistantRunTokenScheme));

    /// <summary>The runner a runner token authenticated as; null when the request carries no such identity.</summary>
    public static AssistantRunnerIdentity RunnerOf(ClaimsPrincipal principal)
    {
        var identity = principal?.Identities.FirstOrDefault(i => i is { IsAuthenticated: true } && i.AuthenticationType == AuthenticationSchemeConstants.AssistantRunnerTokenScheme);

        if (identity == null || !Guid.TryParse(identity.FindFirst(RunnerId)?.Value, out var id) || !int.TryParse(identity.FindFirst(RunnerUserId)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var userId)) return null;

        return new AssistantRunnerIdentity(id, userId, identity.FindFirst(RunnerName)?.Value);
    }

    /// <summary>The attempt a run token authenticated; null when the request carries no such identity.</summary>
    public static AssistantRunIdentity RunOf(ClaimsPrincipal principal)
    {
        var identity = principal?.Identities.FirstOrDefault(i => i is { IsAuthenticated: true } && i.AuthenticationType == AuthenticationSchemeConstants.AssistantRunTokenScheme);

        if (identity == null) return null;

        var ok = Guid.TryParse(identity.FindFirst(RunId)?.Value, out var run) & Guid.TryParse(identity.FindFirst(RunConversationId)?.Value, out var conversation) & Guid.TryParse(identity.FindFirst(RunRunnerId)?.Value, out var runner)
            & int.TryParse(identity.FindFirst(RunAttempt)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var attempt) & int.TryParse(identity.FindFirst(RunUserId)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var userId) & int.TryParse(identity.FindFirst(RunSpaceId)?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var spaceId);

        return ok ? new AssistantRunIdentity(run, conversation, attempt, userId, spaceId, runner, identity.FindFirst(RunHarness)?.Value) : null;
    }
}
