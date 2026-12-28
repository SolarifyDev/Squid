using System.Text.Json;
using System.Text.Json.Serialization;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Message.Models.Deployments.Execution;

namespace Squid.Core.Services.Deployments.Checkpoints;

/// <summary>
/// Pure read/modify helpers for the deployment checkpoint's in-flight-scripts
/// list — the JSON array of <c>{ "m": machineId, "s": stepId, "a": actionId,
/// "t": scriptTicket }</c> entries stored on
/// <see cref="Persistence.Entities.Deployments.DeploymentExecutionCheckpoint.InFlightScriptsJson"/>.
///
/// <para>It records the ScriptTicket of a script dispatched to a Halibut agent
/// but not yet observed to completion, so a resumed deployment can re-attach to
/// a still-running script (probe the agent with the same ticket) instead of
/// launching a duplicate. The entry is keyed by the <see cref="DispatchSlot"/>
/// (machine + step + action), NOT by the machine alone: a parallel batch can
/// dispatch MORE THAN ONE script to the SAME machine at once (two
/// <c>StartWithPrevious</c> steps sharing a target role), and a machine-only key
/// would let the second dispatch re-attach to the first's ticket and skip its
/// own script. Scoping to the dispatch unit keeps concurrent same-machine
/// dispatches independent — live AND on resume (each re-attaches to its own
/// ticket).</para>
///
/// <para>No I/O or locking here — the store layer owns persistence and the
/// per-task write serialisation; this type is pure so the add/remove/lookup
/// semantics are unit-testable in isolation.</para>
/// </summary>
public static class InFlightScriptMap
{
    private sealed record Entry(
        [property: JsonPropertyName("m")] int MachineId,
        [property: JsonPropertyName("s")] int StepId,
        [property: JsonPropertyName("a")] int ActionId,
        [property: JsonPropertyName("t")] string Ticket,
        [property: JsonPropertyName("v"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Protocol = null,
        [property: JsonPropertyName("e"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ScriptDispatchEndpoint? Endpoint = null);

    /// <summary>Record (or replace) the in-flight ticket for one dispatch slot (a V1 dispatch).</summary>
    public static string Add(string json, DispatchSlot slot, string scriptTicket)
        => Add(json, slot, scriptTicket, ScriptProtocolVersion.V1);

    /// <summary>
    /// Record (or replace) the in-flight ticket together with the protocol version it was dispatched
    /// with. A V1 entry omits the <c>"v"</c> field, so V1 records stay byte-identical to what servers
    /// without version negotiation wrote and read; only a non-V1 entry carries <c>"v"</c>.
    /// </summary>
    public static string Add(string json, DispatchSlot slot, string scriptTicket, ScriptProtocolVersion protocol, ScriptDispatchEndpoint? endpoint = null)
    {
        var entries = Parse(json);

        entries.RemoveAll(e => Matches(e, slot));
        entries.Add(new Entry(slot.MachineId, slot.StepId, slot.ActionId, scriptTicket, protocol == ScriptProtocolVersion.V1 ? null : protocol.ToString(), endpoint));

        return Serialize(entries);
    }

    /// <summary>Drop a dispatch slot's in-flight ticket once its script is
    /// observed to completion. Removing an absent slot is a no-op.</summary>
    public static string Remove(string json, DispatchSlot slot)
    {
        var entries = Parse(json);

        entries.RemoveAll(e => Matches(e, slot));

        return Serialize(entries);
    }

    /// <summary>The recorded in-flight ticket for a dispatch slot, or
    /// <see langword="null"/> if none.</summary>
    public static string? TryGet(string json, DispatchSlot slot)
        => Parse(json).FirstOrDefault(e => Matches(e, slot))?.Ticket;

    /// <summary>
    /// The protocol version the slot's script was dispatched with. A record without the field (written
    /// before version negotiation existed) is V1. A version this server does not know throws rather than
    /// guessing V1: probing a script in a dialect it was not started with can read "unknown" and re-run it.
    /// </summary>
    public static ScriptProtocolVersion GetProtocol(string json, DispatchSlot slot)
    {
        var recorded = Parse(json).FirstOrDefault(e => Matches(e, slot))?.Protocol;

        if (string.IsNullOrEmpty(recorded)) return ScriptProtocolVersion.V1;

        if (Enum.TryParse<ScriptProtocolVersion>(recorded, ignoreCase: false, out var version) && Enum.IsDefined(version)) return version;

        throw new UnsupportedScriptProtocolException(recorded);
    }

    /// <summary>Every recorded in-flight script with the protocol version it was dispatched with (V1 when the record has no version, null when unrecognised).</summary>
    public static IReadOnlyList<InFlightScript> List(string json)
        => Parse(json).Select(e => new InFlightScript(new DispatchSlot(e.MachineId, e.StepId, e.ActionId), e.Ticket, ParseProtocol(e.Protocol)) { Endpoint = e.Endpoint }).ToList();

    private static ScriptProtocolVersion? ParseProtocol(string? recorded)
    {
        if (string.IsNullOrEmpty(recorded)) return ScriptProtocolVersion.V1;

        return Enum.TryParse<ScriptProtocolVersion>(recorded, ignoreCase: false, out var version) && Enum.IsDefined(version) ? version : null;
    }

    /// <summary>True if ANY in-flight entry targets <paramref name="machineId"/> — i.e. a script
    /// is dispatched to that machine's agent and not yet observed to completion. Used by the
    /// tentacle upgrade to defer restarting an agent that has a deployment script in flight.</summary>
    public static bool ContainsMachine(string json, int machineId)
        => Parse(json).Any(e => e.MachineId == machineId);

    private static bool Matches(Entry entry, DispatchSlot slot)
        => entry.MachineId == slot.MachineId && entry.StepId == slot.StepId && entry.ActionId == slot.ActionId;

    private static List<Entry> Parse(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();

        try
        {
            return JsonSerializer.Deserialize<List<Entry>>(json) ?? new();
        }
        catch (JsonException)
        {
            // A malformed column (manual edit, partial write) OR a row written in
            // the legacy machine-keyed object shape by an older server must not
            // crash the deploy — treat it as empty and let the executor
            // re-dispatch fresh.
            return new();
        }
    }

    private static string Serialize(List<Entry> entries) => JsonSerializer.Serialize(entries);
}
