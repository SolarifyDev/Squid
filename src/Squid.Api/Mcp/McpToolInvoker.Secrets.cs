using ModelContextProtocol.Protocol;
using Squid.Api.Mcp.Exceptions;
using Squid.Api.Routing;
using Squid.Core.Services.Plans;
using Squid.Message.Models.Plans;
using Squid.Message.Requests.Plans;

namespace Squid.Api.Mcp;

/// <summary>
/// Secrets through MCP. No argument may carry one (<see cref="McpPlainSecretScanner"/>): a plan asks for it with <c>{"$secret": "new"}</c>, and the
/// preview answers the slots it waits for. A client that declared MRTR and URL elicitation is asked to send the person to each slot's Squid page,
/// once per slot, with a request state sealed to this caller and this tool call that names the slots by where they go; its retry puts them back
/// in place of the <c>new</c> markers, waits briefly for a save still on its way, and previews again, until every slot is filled (or the person
/// declines, which answers the plain result). Any other client
/// gets the plain result: the links and <c>previewAgainWith</c>, the arguments to preview again with once the person entered them. The server
/// never asks for a secret in a form the client can read, and no link carries anything but the slot id.
/// </summary>
public sealed partial class McpToolInvoker
{
    /// <summary>The prefix of the input keys a secret request asks under, one per slot (<c>secret-0</c>, <c>secret-1</c>, …).</summary>
    public const string SecretInputKeyPrefix = "secret-";

    // Before anything is bound: a value that looks like a credential has already passed through the model, so nothing with it is sent.
    private void EnsureNoPlainSecrets()
    {
        if (McpPlainSecretScanner.Find(_ctx.Request.Arguments) is not { } found) return;

        throw new SecretInPlainArgumentException(_ctx.Tool.Definition.Name, found.Argument, found.LooksLike);
    }

    // The retry of a preview whose secrets the person was sent to enter: the slots asked for replace the "new" markers, exactly where they were.
    // The person said they entered them, so the page's save may still be on its way: the retry waits a little for it before it asks again.
    private async Task ResumeAskedSecretsAsync(CancellationToken ct)
    {
        if (_ctx.Request.RequestState == null || _ctx.Bound.Message is not CreatePlanRequest preview) return;

        var caller = Caller();
        var state = secretStates.Open(_ctx.Request.RequestState, caller, McpSecretStateCodec.ArgumentsDigest(_ctx.Tool.Definition.Name, _ctx.Request.Arguments), DateTimeOffset.UtcNow);

        _ctx.AskedSlots.AddRange(state.Slots);
        preview.Operations = PlanSecrets.WithSlots(preview.Operations ?? [], state.Slots.Select(s => (s.Path, s.SlotId)));

        if (!PersonDeclined()) await slots.WaitWhilePendingAsync(state.Slots.Select(s => s.SlotId).Distinct().ToList(), caller.UserId, slotSetting.FillWait, ct).ConfigureAwait(false);
    }

    private void AskForSecrets()
    {
        if (!EnvelopeData.IsSuccess(_ctx.Response) || EnvelopeData.Of(_ctx.Response) is not PlanDto { SecretsNeeded.Count: > 0 } plan) return;

        foreach (var needed in plan.SecretsNeeded) needed.Url = Absolute(needed.Url);

        if (!_ctx.Request.CanElicitUrl || PersonDeclined() || !HasFullLinks(plan)) return;

        throw AskToEnterSecrets(plan);
    }

    private InputRequiredException AskToEnterSecrets(PlanDto plan)
    {
        var caller = Caller();
        var slots = _ctx.AskedSlots.Where(a => plan.SecretsNeeded.All(n => n.Path != a.Path)).Concat(plan.SecretsNeeded.Select(n => new McpSecretStateSlot(n.SlotId, n.Path))).ToList();
        var state = secretStates.Seal(new McpSecretStatePayload { UserId = caller.UserId, ApiKeyId = caller.ApiKeyId, ArgumentsDigest = McpSecretStateCodec.ArgumentsDigest(_ctx.Tool.Definition.Name, _ctx.Request.Arguments), Slots = slots, ExpiresAt = (DateTimeOffset.UtcNow + slotSetting.Lifetime).ToUnixTimeSeconds() });
        var inputs = plan.SecretsNeeded.DistinctBy(n => n.SlotId).Select((needed, index) => KeyValuePair.Create($"{SecretInputKeyPrefix}{index}", InputRequest.ForElicitation(SecretPage(needed)))).ToDictionary();

        Log.Information("MCP tool {Tool} sends the person to enter {Count} secret(s) in Squid", _ctx.Tool.Definition.Name, inputs.Count);

        return new InputRequiredException(inputs, state);
    }

    private static ElicitRequestParams SecretPage(PlanSecretNeededDto needed) => new() { Mode = "url", Url = needed.Url, ElicitationId = needed.SlotId, Message = $"Squid needs '{PersonText.Value(needed.Label)}' for the plan your assistant prepared. Enter it on this Squid page, signed in as yourself; it is never shown to the assistant." };

    // An answer other than accept (decline, cancel) for any slot: the person is not sent again; the plain result tells the agent what is missing.
    private bool PersonDeclined() => _ctx.Request.RequestState != null && _ctx.Request.InputResponses?.Values.Any(r => r.Deserialize(InputResponse.ElicitResultJsonTypeInfo) is not { IsAccepted: true }) == true;

    // A link must open from the person's browser. Without a configured external URL it is made absolute with the origin this request came to,
    // but only for a request from this very machine: elsewhere the Host header is the client's word, and a link a person trusts must not be
    // built from it. Then the path stays a path, the person is told to open it in Squid, and nobody is sent there by URL elicitation.
    // (On Unix a rooted path parses as an absolute file URI, so the scheme is what tells a link from a path.)
    private string Absolute(string url)
    {
        if (IsWebLink(url) || httpContext.HttpContext is not { } context || !IsFromThisMachine(context)) return url;

        return $"{context.Request.Scheme}://{context.Request.Host}{context.Request.PathBase}{url}";
    }

    private static bool IsFromThisMachine(HttpContext context) => context.Connection.RemoteIpAddress is { } address && System.Net.IPAddress.IsLoopback(address);

    private static bool HasFullLinks(PlanDto plan)
    {
        if (plan.SecretsNeeded.All(n => IsWebLink(n.Url))) return true;

        Log.Warning("Secret slot links cannot be made absolute: set ServerUrl:ExternalUrl so a person can be sent to the Squid page that collects a secret");

        return false;
    }

    internal static bool IsWebLink(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp);
}
