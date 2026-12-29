using System.Text.Json.Serialization;

namespace Squid.Message.Enums.Apps;

/// <summary>Where a setup run is. Stored by name in <c>app_setup_run.step</c>: never rename.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AppSetupStep
{
    /// <summary>Before anything is published; the run can still be cancelled without a trace.</summary>
    Prepare = 0,

    /// <summary>The project, the release and the deployment are being made.</summary>
    Publish = 1,

    /// <summary>The deployment runs on the server.</summary>
    Verify = 2,

    /// <summary>Before <see cref="Prepare"/>, only for a run from a repository: what it publishes is being fetched and stored.</summary>
    Fetch = 3
}
