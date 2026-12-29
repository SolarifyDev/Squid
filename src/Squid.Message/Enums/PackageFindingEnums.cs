using System.Text.Json.Serialization;

namespace Squid.Message.Enums;

/// <summary>How sure a finding is. Sent and stored by name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum FindingConfidence
{
    Low = 1,
    Medium = 2,
    High = 3
}

/// <summary>Who can give an environment variable its value. Sent and stored by name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PackageVariableKind
{
    /// <summary>Squid knows it: the port, the public address, that this is production. A project with a Dockerfile of its own gets the port only if its image does not set one, which is known once it is built.</summary>
    Platform = 1,

    /// <summary>Any long random text does, as long as it stays the same.</summary>
    RandomSecret = 2,

    /// <summary>It points to a database, a cache or another service.</summary>
    Service = 3,

    /// <summary>The project's own example value can be used.</summary>
    Default = 4,

    /// <summary>Only the person has it.</summary>
    Person = 5
}
