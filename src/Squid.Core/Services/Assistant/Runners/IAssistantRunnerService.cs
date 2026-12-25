using Squid.Message.Commands.Assistant;
using Squid.Message.Models.Assistant.Runners;
using Squid.Message.Requests.Assistant;
using Squid.Message.Response;

namespace Squid.Core.Services.Assistant.Runners;

/// <summary>
/// A person's paired computers. Pairing, listing and removing need a person signed in interactively (never an API key or an AI agent) and "My computer" switched on for pairing; everything is scoped to the caller's own computers (someone
/// else's is not found). The runner side starts at the one-time code (<see cref="PairAsync"/>) and then at the token (<see cref="AuthenticateAsync"/>): neither is a user, and neither can do anything a user can.
/// </summary>
public interface IAssistantRunnerService : IScopedDependency
{
    Task<AssistantRunnerPairingDto> CreatePairingAsync(CancellationToken ct);

    Task<PagedResult<AssistantRunnerDto>> ListAsync(ListAssistantRunnersRequest request, CancellationToken ct);

    /// <summary>Revokes at once. Throws <c>RunnerNotFoundException</c> for a computer that is not the caller's (or already removed).</summary>
    Task RevokeAsync(DeleteAssistantRunnerCommand command, CancellationToken ct);

    /// <summary>Exchanges a pairing code for the runner's token. One answer, <c>RunnerPairingInvalidException</c>, for a wrong, used or expired code; wrong codes are counted per <paramref name="address"/>.</summary>
    Task<AssistantRunnerPairedDto> PairAsync(PairAssistantRunnerBody body, string address, CancellationToken ct);

    /// <summary>Who the runner token is. Throws <c>RunnerTokenInvalidException</c> for one that is not shaped like a token or unknown, and <c>RunnerRevokedException</c> for a revoked computer's. A good one counts as a sign of life.</summary>
    Task<AssistantRunnerIdentity> AuthenticateAsync(string token, CancellationToken ct);

    Task<RunnerPresenceDto> UpdatePresenceAsync(AssistantRunnerIdentity runner, RunnerPresenceBody body, CancellationToken ct);
}
