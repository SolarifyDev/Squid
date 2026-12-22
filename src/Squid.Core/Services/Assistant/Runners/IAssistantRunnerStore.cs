using Squid.Message.Response;

namespace Squid.Core.Services.Assistant.Runners;

/// <summary>
/// The tables of paired computers and their one-time pairing codes. Only hashes of the code and of the token are stored. Every statement is one compare-and-set (or one short transaction) on a connection of its own, so a code
/// cannot be redeemed twice by two requests at once, and a revoked computer is refused by the next statement that looks at it.
/// </summary>
public interface IAssistantRunnerStore : ISingletonDependency
{
    /// <summary>Makes <paramref name="codeHash"/> the person's one open pairing code (an earlier one stops working); answers when it expires, by the database's clock.</summary>
    Task<DateTimeOffset> SavePairingAsync(int userId, string codeHash, CancellationToken ct);

    /// <summary>How many computers of the person are paired and not removed.</summary>
    Task<int> CountActiveAsync(int userId, CancellationToken ct);

    /// <summary>Spends the code (once, while it is unexpired) and makes the computer it pairs, in one statement. Null when the code is unknown, used or expired, or when its person already has <see cref="AssistantRunnerLimits.MaxRunnersPerUser"/> computers (the code is then not spent).</summary>
    Task<AssistantRunnerRecord> RedeemPairingAsync(string codeHash, Guid runnerId, string name, string platform, string version, string tokenHash, CancellationToken ct);

    /// <summary>The computer whose token has this hash (revoked ones too, so the caller can say so); null when none.</summary>
    Task<AssistantRunnerRecord> FindByTokenHashAsync(string tokenHash, CancellationToken ct);

    Task<AssistantRunnerRecord> FindAsync(Guid runnerId, CancellationToken ct);

    /// <summary>Records a sign of life, at most once every few seconds per computer.</summary>
    Task TouchAsync(Guid runnerId, CancellationToken ct);

    /// <summary>Records what the computer says it is and which harnesses it found. False when it was revoked.</summary>
    Task<bool> UpdatePresenceAsync(Guid runnerId, string name, string platform, string version, string harnessesJson, CancellationToken ct);

    /// <summary>The person's own computers that were not revoked, newest first.</summary>
    Task<PagedResult<AssistantRunnerRecord>> ListAsync(int userId, int skip, int take, CancellationToken ct);

    /// <summary>
    /// Revokes the person's computer in one transaction: its token stops working, the approvals its runs wait for are rejected and every run it has in progress ends Failed with <c>RunnerRevoked</c> (with its final events). False when it
    /// is not the person's or was already revoked.
    /// </summary>
    Task<bool> RevokeAsync(Guid runnerId, int userId, CancellationToken ct);

    /// <summary>Whether any computer is paired and not revoked: what decides if the server's worker has anything of the "My computer" engine to look after.</summary>
    Task<bool> AnyActiveAsync(CancellationToken ct);
}
