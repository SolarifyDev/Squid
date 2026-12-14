using Squid.Core.Services.AiAgents;
using Squid.Core.Services.AiAgents.Exceptions;
using Squid.Core.Services.Idempotency;
using Squid.Core.Services.Plans.Exceptions;
using Squid.Core.Services.Secrets.Exceptions;
using Squid.Core.Services.Security;
using Squid.Message.Enums.AiAgents;
using Squid.Message.Enums.Plans;
using Squid.Message.Enums.Secrets;
using Squid.Message.Models.Plans;
using Squid.Message.Models.Secrets;

namespace Squid.Core.Services.Plans;

/// <summary>
/// Secret markers in a plan (<see cref="PlanSecrets"/>). A preview checks each one goes in a secret field of the body, refuses a secret an AI
/// agent wrote out itself, asks for a slot bound to each <c>new</c> marker's field, and blocks the operation on every slot nobody filled yet,
/// listing it in <c>secretsNeeded</c>; the operation is checked with a placeholder there, so a check on that field waits for the apply, and the
/// token expires no later than the first slot it uses. The apply checks every slot is still usable before it takes the token, puts each value in
/// right before the operation is bound, refuses an operation whose bound message would show one (a backstop), and clears the values once the
/// plan applied.
/// </summary>
public partial class PlanService
{
    // ── Preview ─────────────────────────────────────────────────────────────

    // First of all: a name spelled twice decides what binds differently from what any check reads.
    private static void EnsureUnambiguous(OperationContext op)
    {
        if (PlanBodyNames.FirstAmbiguous(op.Operation) is not { } field) return;

        throw new PlanOperationRejectedException([new PlanIssueDto { Code = PlanIssueCodes.AmbiguousProperty, Field = field, Message = $"{field} is named twice, its spellings differing only by case; name every property once" }]);
    }

    private static void FindSecrets(OperationContext op)
    {
        op.Secrets = PlanSecrets.Find(op.Operation);

        if (op.Secrets.FirstOrDefault(s => !PlanSecrets.IsInBody(s) || string.IsNullOrWhiteSpace(s.Source)) is { } misplaced)
            throw new PlanOperationRejectedException([new PlanIssueDto { Code = PlanIssueCodes.SecretNotAllowed, Field = misplaced.Field, Message = $"{misplaced.Field} holds a malformed {{\"$secret\": …}}, or one in a route value; only a secret field of the body takes one" }]);
    }

    private static void EnsureSecretsInSecretFields(OperationContext op)
    {
        var type = op.Bound.Message.GetType();
        var misplaced = op.Secrets.Where(s => !PlanSecrets.IsSecretField(op.Operation, s, type)).ToList();

        if (misplaced.Count > 0)
            throw new PlanOperationRejectedException(misplaced.Select(s => new PlanIssueDto { Code = PlanIssueCodes.SecretNotAllowed, Field = s.Field, Message = $"{s.Field} is not a secret field of {type.Name}; put the value there itself, and {{\"$secret\": …}} only where a password, key or token goes" }).ToList());
    }

    // A value an AI agent wrote into a secret field has passed through the model: it must come through a slot instead.
    private void EnsureNoWrittenOutSecrets(OperationContext op)
    {
        if (!origin.IsAiAgent) return;

        var written = PlanSecrets.LiteralSecretFields(op.Operation, op.Bound.Message.GetType());

        if (written.Count > 0)
            throw new PlanOperationRejectedException(written.Select(field => new PlanIssueDto { Code = PlanIssueCodes.SecretInPlainArgument, Field = field, Message = $"{field} is a secret written out; put {{\"$secret\": \"new\", \"label\": \"…\"}} there and the user enters it in Squid" }).ToList());
    }

    private async Task AskForSecretsAsync(OperationContext op, CancellationToken ct)
    {
        var asksNothing = await AsksNothingAsync(op, ct).ConfigureAwait(false);

        foreach (var site in op.Secrets.Where(s => s.Source != PlanSecrets.Generate)) await AskForSecretAsync(op, site, asksNothing, ct).ConfigureAwait(false);
    }

    // Asking opens a slot and invites a person to type a real secret: not for a change an AI agent's space will refuse (ReadOnly or Disabled: only Enabled lets one through). Only a marker that
    // asks makes this look at the policy, so a plan without one reads nothing more. A message in no space is refused by the dry run, which says so.
    private async Task<bool> AsksNothingAsync(OperationContext op, CancellationToken ct)
    {
        if (!origin.IsAiAgent || op.Secrets.All(s => s.Source != PlanSecrets.New)) return false;

        try
        {
            return await agentGate.AccessOfAsync(op.Bound.Message, ct).ConfigureAwait(false) != AgentAccess.Enabled;
        }
        catch (AiAgentSpaceUnresolvedException)
        {
            return true;
        }
    }

    private async Task AskForSecretAsync(OperationContext op, PlanSecretSite site, bool asksNothing, CancellationToken ct)
    {
        if (asksNothing && site.Source == PlanSecrets.New)
        {
            op.Preview.Blockers.Add(new PlanIssueDto { Code = PlanIssueCodes.AiAgentWritesDisabled, Field = site.Field, Message = $"This space does not allow AI agents to make changes (it is read-only or disabled for them), so the plan cannot be applied and nobody is asked to enter '{LabelOf(site)}'; an owner has to allow agent changes in the space first" });
            return;
        }

        var target = PlanSecrets.TargetOf(op.Operation, site, op.Bound.Message.GetType());
        var slot = site.Source == PlanSecrets.New ? await TryAskAsync(op, site, target, ct).ConfigureAwait(false) : await secrets.FindAsync(site.Source, _ctx.SpaceId, target, ct).ConfigureAwait(false);

        if (slot == null || slot.State == SecretSlotState.Consumed || slot.ExpiresAt <= _ctx.Now)
        {
            if (site.Source != PlanSecrets.New) op.Preview.Blockers.Add(new PlanIssueDto { Code = PlanIssueCodes.SecretSlotUnavailable, Field = site.Field, Message = $"Secret slot {site.Source} is unknown, expired, already used, or was not asked for this field by you in this space; ask for a new one with {{\"$secret\": \"new\", \"label\": \"…\"}}" });
            return;
        }

        if (slot.State == SecretSlotState.Pending) NeedSecret(op, site, slot);
        else _ctx.SecretsExpireAt = _ctx.SecretsExpireAt is { } earliest && earliest < slot.ExpiresAt ? earliest : slot.ExpiresAt;
    }

    private static string LabelOf(PlanSecretSite site) => string.IsNullOrWhiteSpace(site.Label) ? site.Field.Split('/').Last() : site.Label.Trim();

    private async Task<SecretSlotDto> TryAskAsync(OperationContext op, PlanSecretSite site, SecretSlotTarget target, CancellationToken ct)
    {
        var label = LabelOf(site);

        try
        {
            return await secrets.AskAsync(new SecretSlotAsk(_ctx.SpaceId, label, site.Purpose, target), ct).ConfigureAwait(false);
        }
        catch (SecretSlotLimitReachedException limit)
        {
            op.Preview.Blockers.Add(new PlanIssueDto { Code = PlanIssueCodes.SecretSlotLimitReached, Field = site.Field, Message = limit.Message });

            return null;
        }
    }

    private void NeedSecret(OperationContext op, PlanSecretSite site, SecretSlotDto slot)
    {
        var url = secrets.FillUrl(slot.Id);

        op.Preview.Blockers.Add(new PlanIssueDto { Code = PlanIssueCodes.SecretNeeded, Field = site.Field, Message = $"Waiting for a person to enter '{slot.Label}' at {url}" });
        _ctx.SecretsNeeded.Add(new PlanSecretNeededDto { SlotId = slot.Id, Label = slot.Label, Path = $"/operations/{op.Index}{site.Field}", Url = url });
    }

    // A placeholder fails a check of the field's content (a certificate that must parse); that check runs for real when the plan is applied.
    private static void DeferSecretFieldIssues(OperationContext op)
    {
        var sites = op.Secrets.Select(s => new PlanReferenceSite(PlanSecrets.MessageField(s), null, null)).ToList();
        var deferred = op.Preview.Blockers.Where(b => b.Code == PlanIssueCodes.ValidationFailed && b.Field != null && PlanReferences.IsAbout(sites, b.Field)).ToList();

        op.Preview.Blockers.RemoveAll(deferred.Contains);
        op.Preview.Deferred.AddRange(deferred);
    }

    // A token never outlives a secret it uses.
    private DateTimeOffset TokenExpiry() => _ctx.SecretsExpireAt is { } secretsExpire && secretsExpire < _ctx.Now + setting.TokenLifetime ? secretsExpire : _ctx.Now + setting.TokenLifetime;

    // ── Apply ───────────────────────────────────────────────────────────────

    // Before the token is taken: a slot that expired or was used since the preview stops the whole plan, so none of it runs.
    private async Task EnsureSecretsUsableAsync(CancellationToken ct)
    {
        for (var index = 0; index < _ctx.Operations.Count; index++)
        {
            foreach (var site in PlanSecrets.Find(_ctx.Operations[index]))
            {
                if (!await secrets.IsUsableAsync(site, UseFor(index, site), ct).ConfigureAwait(false))
                    throw new PlanOperationRejectedException([new PlanIssueDto { Code = PlanIssueCodes.SecretSlotUnavailable, Field = $"/operations/{index}{site.Field}", Message = $"Secret slot {site.Source} expired or was used since the preview; nothing ran. Ask for it again with {{\"$secret\": \"new\"}} and preview the plan again" }]);
            }
        }
    }

    // The target is read from the operation as previewed, before its references resolve, so it is the one the slot was asked for.
    private async Task<(PlanOperationDto Operation, IReadOnlyCollection<string> Values)> WithSecretValuesAsync(PlanOperationDto resolved, int index, CancellationToken ct)
    {
        var sites = PlanSecrets.Find(resolved);

        if (sites.Count == 0) return (resolved, []);

        EnsureSecretsInSecretFields(new OperationContext { Operation = resolved, Secrets = sites, Bound = _ctx.Previewed[index] });

        var values = new Dictionary<string, string>(StringComparer.Ordinal);

        foreach (var site in sites) values[site.Field] = await secrets.ValueOfAsync(site, UseFor(index, site), index, ct).ConfigureAwait(false);

        return (PlanSecrets.WithValues(resolved, values), values.Values);
    }

    private SecretSlotUse UseFor(int index, PlanSecretSite site) => new(site.Source, null, _ctx.SpaceId, PlanSecrets.TargetOf(_ctx.Operations[index], site, _ctx.Previewed[index].Message.GetType()), _ctx.Token.Id);

    // The backstop: a secret put in must stay a secret of the bound message. If any way of binding made it an ordinary field (a flag that did not
    // bind as checked), the message as stored or logged would hold it in clear, so the operation is refused before it is sent. It fails closed: a
    // value short or common enough to occur in an ordinary field anyway (a three-letter password that is also part of a name) refuses the
    // operation too; such a value is not worth keeping secret, and nothing is ever sent in clear.
    private static void EnsureSecretsHidden(object message, IReadOnlyCollection<string> values)
    {
        if (values.Count == 0) return;

        var shown = SecretJson.Redact(message, IdempotencyJson.ResponseOptions)?.ToJsonString() ?? string.Empty;

        if (values.Any(value => shown.Contains(System.Text.Json.Nodes.JsonValue.Create(value)!.ToJsonString().Trim('"'), StringComparison.Ordinal)))
            throw new PlanOperationRejectedException(PlanIssueCodes.SecretNotAllowed, "A secret would land in a field that is not secret once bound; nothing was sent. Check that every flag a secret depends on is set once");
    }

    // A failure may quote what it was sent (a parser naming the text it could not read): no secret put in comes back in it, whole or in part.
    private List<PlanIssueDto> ScrubbedErrors(List<PlanIssueDto> errors)
    {
        foreach (var error in errors) error.Message = PlanSecrets.Scrub(error.Message, _ctx.SecretValues);

        return errors;
    }

    // Runs with the outcome, never instead of it: a plan that applied has nothing left to resume, so its values are cleared at once.
    private async Task TryReleaseSecretsAsync()
    {
        if (Interrupted || _ctx.OperationResults.Any(r => r.Status != PlanOperationStatus.Applied)) return;

        try
        {
            await secrets.ReleaseAsync(_ctx.Token.Id, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Could not clear the secret values plan {PlanId} used; they are purged when they expire", _ctx.Token.Id);
        }
    }
}
