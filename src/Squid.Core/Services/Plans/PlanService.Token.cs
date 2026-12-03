using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;
using Squid.Message.Enums;
using Squid.Message.Enums.Plans;
using Squid.Message.Models.Plans;

namespace Squid.Core.Services.Plans;

public partial class PlanService
{
    private sealed record IssuedToken(string Text, DateTimeOffset ExpiresAt);

    // ── State fingerprint ───────────────────────────────────────────────────

    private async Task FingerprintStateAsync(CancellationToken ct)
    {
        var resources = new List<StampedResource>();

        foreach (var kind in _ctx.Named.GroupBy(n => n.Kind))
        {
            var stamped = await stamps.StampAsync(kind.Key, kind.Select(n => n.Id).ToList(), ct).ConfigureAwait(false);

            resources.AddRange(stamped.Select(s => new StampedResource(kind.Key, s.Key, s.Value)));
        }

        _ctx.StateFingerprint = StateFingerprint.Of(resources);
    }

    // ── Risk and token ──────────────────────────────────────────────────────

    // A High plan is confirmed by a person in the AI agent's own harness before it is applied; nothing here waits for it.
    // A command that declares no tier counts as High: the guard on every command should make that impossible, and unknown must not mean safe.
    private ChangeRisk PlanRisk() => _ctx.Previews.Select(p => p.Risk ?? ChangeRisk.High).DefaultIfEmpty(ChangeRisk.Low).Max();

    private static bool RequiresConfirmation(ChangeRisk risk) => risk == ChangeRisk.High;

    private IssuedToken IssueToken(ChangeRisk risk)
    {
        if (currentUser.Id is not { } userId || _ctx.Previews.Any(p => p.Outcome == PlanOperationOutcome.Blocked)) return null;

        var expiresAt = _ctx.Now + setting.TokenLifetime;
        var payload = BuildPayload(userId, risk, expiresAt);

        return new IssuedToken(tokens.Issue(payload), DateTimeOffset.FromUnixTimeSeconds(payload.ExpiresAt));
    }

    private PlanTokenPayload BuildPayload(int userId, ChangeRisk risk, DateTimeOffset expiresAt) => new()
    {
        Id = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(16)),
        UserId = userId,
        ApiKeyId = provenance.Current.ApiKeyId,
        Origin = origin.Current,
        SpaceId = _ctx.SpaceId,
        RequestHash = requestHash.Of(_ctx.SpaceId, _ctx.Operations),
        StateFingerprint = _ctx.StateFingerprint,
        Risk = risk,
        RequiresConfirmation = RequiresConfirmation(risk),
        Operations = _ctx.Operations.Count,
        IssuedAt = _ctx.Now.ToUnixTimeSeconds(),
        ExpiresAt = expiresAt.ToUnixTimeSeconds()
    };
}
