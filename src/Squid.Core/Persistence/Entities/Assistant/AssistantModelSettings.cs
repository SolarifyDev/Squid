namespace Squid.Core.Persistence.Entities.Assistant;

/// <summary>The one row of the assistant's model connection (<see cref="SingletonId"/>). Entities the data provider returns carry the decrypted key and fingerprint.</summary>
public class AssistantModelSettings : IEntity<int>, IAuditable
{
    public const int SingletonId = 1;

    public int Id { get; set; } = SingletonId;

    public bool Enabled { get; set; }

    public string Format { get; set; } = "openai-chat";

    public string Endpoint { get; set; } = string.Empty;

    public string Model { get; set; } = string.Empty;

    /// <summary>Protected at rest; decrypted only by the data provider on read.</summary>
    public string ApiKey { get; set; }

    /// <summary>Every optional setting as one JSON document (see <c>AssistantModelOptionsJson</c>); an unset setting is absent. The pre-options columns stay in the table, unmapped, so a replica of the previous version still runs during a rolling deploy.</summary>
    public string Options { get; set; } = "{}";

    /// <summary>Protected at rest: identifies the config of the last fully passing test without being a hash of the key.</summary>
    public string TestedFingerprint { get; set; }

    public DateTimeOffset? TestedDate { get; set; }

    // IAuditable
    public DateTimeOffset CreatedDate { get; set; }
    public int CreatedBy { get; set; }
    public DateTimeOffset LastModifiedDate { get; set; }
    public int LastModifiedBy { get; set; }
}
