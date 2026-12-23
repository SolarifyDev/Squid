using Squid.Message.Enums.Events;

namespace Squid.Message.Models.Events;

/// <summary>
/// Input to <c>IEventService.RecordAsync</c> — consolidates the event fields into
/// a single record (the call has more than the 5-parameter cap). Provenance
/// (user / established-with / user-agent) is resolved by the service from the
/// ambient request context, NOT supplied here.
/// </summary>
public sealed record RecordEventRequest
{
    public required EventCategory Category { get; init; }

    public required int SpaceId { get; init; }

    public int? ProjectId { get; init; }
    public int? ReleaseId { get; init; }
    public int? DeploymentId { get; init; }
    public int? EnvironmentId { get; init; }
    public int? MachineId { get; init; }
    public int? ServerTaskId { get; init; }

    /// <summary>The audited document's own id (document Created/Modified/Deleted events); paired with the document type in the references.</summary>
    public int? DocumentId { get; init; }

    /// <summary>Structured message arguments; serialized to the jsonb references column by the service.</summary>
    public object? References { get; init; }

    /// <summary>
    /// Optional fallback actor user id for pre-session authentication events (such as anonymous login MFA enrollment
    /// or recovery-code sign-in) where no authenticated session user exists; ignored whenever a non-internal
    /// <c>ICurrentUser</c> with a resolved <c>Id</c> is present.
    /// </summary>
    public int? ActorUserId { get; init; }

    /// <summary>Optional fallback actor username paired with <see cref="ActorUserId"/>.</summary>
    public string? ActorUsername { get; init; }
}
