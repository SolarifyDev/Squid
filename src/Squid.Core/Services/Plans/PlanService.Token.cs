using System.Security.Cryptography;
using Microsoft.AspNetCore.WebUtilities;
using Squid.Core.Services.AiAgents;
using Squid.Core.Services.Plans.Approvals;
using Squid.Core.Services.Plans.Previewers;
using Squid.Message.Commands;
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
        _ctx.Stamped = await StampAsync(_ctx.Named, ct).ConfigureAwait(false);
        _ctx.StateFingerprint = StateFingerprint.Of(_ctx.Stamped, _ctx.OperationStamps);
    }

    // What an operation's own checks found, stamped by its previewer when it stamps state; the stamp of one that cannot be stamped now never matches.
    private async Task<string> StampOperationAsync(BoundOperation bound, CancellationToken ct)
    {
        var message = bound.Message;

        if (PreviewerOf(message.GetType()) is not IOperationStateStamper stamper) return null;

        try
        {
            return await stamper.StampAsync(message, bound.References, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Warning(ex, "Could not stamp the state of {Message} for a plan", message.GetType().Name);

            return $"unavailable:{Guid.NewGuid():N}";
        }
    }

    private async Task<List<StampedResource>> StampAsync(IEnumerable<(ResourceKind Kind, int Id)> named, CancellationToken ct)
    {
        var resources = new List<StampedResource>();

        foreach (var kind in named.Distinct().GroupBy(n => n.Kind))
        {
            var stamped = await stamps.StampAsync(kind.Key, kind.Select(n => n.Id).ToList(), ct).ConfigureAwait(false);

            resources.AddRange(stamped.Select(s => new StampedResource(kind.Key, s.Key, s.Value)));
        }

        return resources;
    }

    // ── Risk and token ──────────────────────────────────────────────────────

    // A High plan is confirmed by a person in the AI agent's own harness before it is applied; nothing here waits for it.
    // A command that declares no tier counts as High: the guard on every command should make that impossible, and unknown must not mean safe.
    private ChangeRisk PlanRisk() => _ctx.Previews.Select(p => OperationRisk(p.Risk, p.RiskReasons)).DefaultIfEmpty(ChangeRisk.Low).Max();

    // For an AI agent an operation that touches a protected environment weighs High whatever it declares; for anyone else protection changes nothing.
    private ChangeRisk OperationRisk(ChangeRisk? declared, IReadOnlyCollection<PlanRiskReasonDto> reasons) => AgentRiskPolicy.EffectiveRisk(declared, origin.IsAiAgent && reasons.Count > 0);

    // What needs a person's confirmation is PlanConfirmationDecision's: High risk for anyone, and every change the in-product assistant applies.
    private bool RequiresConfirmation(ChangeRisk risk) => PlanConfirmationDecision.IsRequired(origin.Current, risk);

    // A decision only a person may take needs one whatever the risk.
    private static IReadOnlyList<string> PersonsDecisionsOf(BoundOperation bound) => (bound?.Message as ITakesPersonsDecision)?.PersonsDecisions ?? [];

    private IssuedToken IssueToken(ChangeRisk risk)
    {
        if (currentUser.Id is not { } userId || _ctx.Previews.Any(p => p.Outcome == PlanOperationOutcome.Blocked)) return null;

        var expiresAt = TokenExpiry();
        var payload = BuildPayload(userId, risk, expiresAt);

        return new IssuedToken(tokens.Issue(payload), DateTimeOffset.FromUnixTimeSeconds(payload.ExpiresAt));
    }

    private PlanTokenPayload BuildPayload(int userId, ChangeRisk risk, DateTimeOffset expiresAt) => new()
    {
        Id = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(16)),
        UserId = userId,
        ApiKeyId = provenance.Current.ApiKeyId,
        SpaceId = _ctx.SpaceId,
        RequestHash = requestHash.Of(_ctx.SpaceId, _ctx.Operations),
        StateFingerprint = _ctx.StateFingerprint,
        Risk = risk,
        RequiresConfirmation = RequiresConfirmation(risk) || _ctx.TakesPersonsDecision,
        Operations = _ctx.Operations.Count,
        IssuedAt = _ctx.Now.ToUnixTimeSeconds(),
        ExpiresAt = expiresAt.ToUnixTimeSeconds()
    };
}
