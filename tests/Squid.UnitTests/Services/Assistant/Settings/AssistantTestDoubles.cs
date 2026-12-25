using System.Linq;
using System.Runtime.CompilerServices;
using Squid.Core.Persistence.Entities.Assistant;
using Squid.Core.Services.Assistant.Models;
using Squid.Core.Services.Assistant.Settings;
using Squid.Message.Enums.Assistant;
using Squid.Message.Models.Assistant;

namespace Squid.UnitTests.Services.Assistant.Settings;

internal sealed class FakeAssistantModelDataProvider : IAssistantModelDataProvider
{
    public AssistantModelSettings Row { get; private set; }

    /// <summary>How many times the decrypting read was asked for: a run does it once, whatever its length.</summary>
    public int Reads { get; private set; }

    public Task<AssistantModelSettings> GetAsync(CancellationToken ct)
    {
        Reads++;

        return Task.FromResult(Row == null ? null : Clone(Row));
    }

    public Task SaveAsync(AssistantModelSettings settings, CancellationToken ct)
    {
        var fingerprint = Row?.TestedFingerprint;
        var date = Row?.TestedDate;

        Row = Clone(settings);
        Row.TestedFingerprint = fingerprint;
        Row.TestedDate = date;

        return Task.CompletedTask;
    }

    public Task RecordTestPassedAsync(string fingerprint, CancellationToken ct)
    {
        Row ??= new AssistantModelSettings();
        Row.TestedFingerprint = fingerprint;
        Row.TestedDate = DateTimeOffset.UtcNow;

        return Task.CompletedTask;
    }

    private static AssistantModelSettings Clone(AssistantModelSettings s) => new()
    {
        Enabled = s.Enabled, Format = s.Format, Endpoint = s.Endpoint, Model = s.Model, ApiKey = s.ApiKey,
        Options = s.Options,
        TestedFingerprint = s.TestedFingerprint, TestedDate = s.TestedDate
    };
}

/// <summary>A model client whose answer a test scripts; every connection it was called with is kept.</summary>
internal sealed class FakeModelClient(string kind, Func<ModelConnection, IEnumerable<ModelStreamEvent>> answer) : IModelClient
{
    public List<ModelConnection> Connections { get; } = new();

    public string Kind => kind;

    public AssistantModelFormatDescriptor Describe() => new()
    {
        Kind = kind,
        DisplayName = kind,
        Fields = [new AssistantModelFieldDescriptor { Key = "endpoint", Required = true }, new AssistantModelFieldDescriptor { Key = "apiKey", Kind = AssistantModelFieldKind.Secret, Required = kind == "needs-key" }, new AssistantModelFieldDescriptor { Key = "model", Required = true }]
    };

    public async IAsyncEnumerable<ModelStreamEvent> StreamAsync(ModelConnection connection, ModelRequest request, [EnumeratorCancellation] CancellationToken ct)
    {
        Connections.Add(connection);

        foreach (var ev in answer(connection))
        {
            await Task.Yield();

            yield return ev;
        }
    }

    public static IEnumerable<ModelStreamEvent> CallsEcho(ModelConnection _) => Finish([new ModelToolCall("c1", "echo", "{\"text\":\"ping\"}")]);

    public static IEnumerable<ModelStreamEvent> OnlyText(ModelConnection _) => Finish([], "I will not call tools");

    private static IEnumerable<ModelStreamEvent> Finish(IReadOnlyList<ModelToolCall> calls, string text = null)
    {
        foreach (var call in calls) yield return new ModelToolCallCompleted(call);

        yield return new ModelFinished(ModelMessage.FromAssistant(text, calls), calls.Count > 0 ? ModelStopReason.ToolUse : ModelStopReason.EndTurn, new ModelUsage(1, 1));
    }
}

/// <summary>A context probe a test scripts: it succeeds with some text, or fails with a reason.</summary>
internal sealed class FakeContextProbe(ContextProbeResult result = null) : IAssistantContextProbe
{
    public int Reads { get; private set; }

    public Task<ContextProbeResult> ReadAsync(CancellationToken ct)
    {
        Reads++;

        return Task.FromResult(result ?? new ContextProbeResult(true, "{\"caller\":\"test\"}", null));
    }
}
