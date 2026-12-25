using Squid.Api.Assistant.Runs.Exceptions;
using System.Text.Json;
using Squid.Core.Services.Assistant.Runs;
using Squid.Message.Models.Assistant;

namespace Squid.Api.Assistant.Runs;

public sealed partial class AssistantRunExecution
{
    private async Task EmitStartedAsync()
    {
        var kind = _ctx.Claim.Attempt > 1 ? AssistantEventKinds.RunResumed : AssistantEventKinds.RunStarted;

        await EmitAsync(kind, new { attempt = _ctx.Claim.Attempt });
    }

    private async Task EmitAsync(string kind, object payload) => Held(await runs.AppendEventsAsync(_ctx.Claim.RunId, _ctx.Claim.Attempt, [new RunEvent(kind, JsonSerializer.Serialize(payload))], _ctx.Token));

    private async Task BufferTextAsync(string text)
    {
        _ctx.PendingText.Append(text);

        if (_ctx.PendingText.Length >= AssistantRunTimings.TextFlushChars || DateTime.UtcNow - _ctx.LastFlush >= AssistantRunTimings.TextFlushInterval) await FlushTextAsync();
    }

    private async Task FlushTextAsync()
    {
        _ctx.LastFlush = DateTime.UtcNow;

        if (_ctx.PendingText.Length == 0) return;

        var text = _ctx.PendingText.ToString();

        _ctx.PendingText.Clear();
        _ctx.TextShown = true;

        await EmitAsync(AssistantEventKinds.TextDelta, new { text });
    }

    private void Held(bool written)
    {
        if (written) return;

        _ctx.Lost = true;

        throw new AssistantRunLostException(_ctx.Claim.RunId);
    }
}
