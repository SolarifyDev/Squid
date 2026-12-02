namespace Squid.Message.Requests.Events;

/// <summary>The filters every read of the audit-event feed takes: the space, the documents the events are about, and the id the events precede.</summary>
public interface IEventFilter
{
    int? SpaceId { get; }

    int? ProjectId { get; }

    int? ReleaseId { get; }

    int? DeploymentId { get; }

    int? EnvironmentId { get; }

    int? MachineId { get; }

    string DocumentType { get; }

    int? DocumentId { get; }

    long? BeforeId { get; }
}
