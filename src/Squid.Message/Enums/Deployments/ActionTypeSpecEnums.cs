using System.Text.Json.Serialization;

namespace Squid.Message.Enums.Deployments;

/// <summary>Whether an action type can run. Reserved types have a constant but no handler, so they are hidden from agents.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ActionTypeStatus
{
    Supported = 0,
    Reserved = 1
}

/// <summary>The group an action type is listed under.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ActionTypeCategory
{
    Script = 0,
    Package = 1,
    Windows = 2,
    Kubernetes = 3,
    Approval = 4,
    HealthCheck = 5,
    OpenClaw = 6,
    Other = 7
}

/// <summary>Whether an action runs once per matched target or once for the whole step.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ActionTypeScope
{
    Target = 0,
    Step = 1
}

/// <summary>Where the action's work executes.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ActionRunsOn
{
    Target = 0,
    Server = 1
}

/// <summary>A kind of deployment target an action type accepts. <see cref="Server"/> is the Squid server itself (a step with RunOnServer).</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ActionTargetKind
{
    Server = 0,
    Ssh = 1,
    TentacleListening = 2,
    TentaclePolling = 3,
    KubernetesApi = 4,
    KubernetesAgent = 5,
    OpenClaw = 6
}

/// <summary>How an action references feed packages.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ActionPackageModel
{
    None = 0,

    /// <summary>One package per action, through the action's FeedId and PackageId properties.</summary>
    Action = 1,

    /// <summary>One package per container, through each container's FeedId and PackageId.</summary>
    PerContainer = 2,

    /// <summary>A Helm chart from a Helm feed, through the action's FeedId and PackageId properties.</summary>
    HelmChart = 3
}

/// <summary>The value shape of an action property. Every value is stored as a string.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum ActionPropertyType
{
    String = 0,
    Text = 1,
    Bool = 2,
    Int = 3,
    Enum = 4,
    Json = 5,
    Yaml = 6,
    Path = 7,
    Script = 8,

    /// <summary>A JSON array of ids (a field such as an action's environments), not a string property.</summary>
    IdList = 9
}

/// <summary>
/// Where a property is written in a step: a key of the action's <c>properties</c> (every type-specific property), a key of the step's
/// <c>properties</c>, or a field of the step or of the action itself, named by its JSON name.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PropertyLocation
{
    ActionProperty = 0,
    StepProperty = 1,
    StepField = 2,
    ActionField = 3
}

/// <summary>When a property must be set.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PropertyRequirement
{
    Never = 0,
    Always = 1,

    /// <summary>Required when the condition in <c>RequiredWhen</c> holds.</summary>
    When = 2
}
