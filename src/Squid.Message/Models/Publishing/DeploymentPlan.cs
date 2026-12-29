using System.Text.Json.Serialization;

namespace Squid.Message.Models.Publishing;

/// <summary>
/// What a recipe wants a published package to be deployed with: an ordered list of steps made of existing action types, and the inputs the person
/// publishing has to give. It is data only: turning it into a project and a deployment process is the template applier's job.
/// </summary>
public class DeploymentPlan
{
    public List<PlanStep> Steps { get; set; } = new();

    public List<PlanInput> Inputs { get; set; } = new();

    /// <summary>How the project is built, when Squid does that with a Dockerfile of its own; null otherwise. Only to be shown: the steps hold everything that runs.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BuildDescription Build { get; set; }
}

public class PlanStep
{
    public string Name { get; set; }

    public List<string> TargetRoles { get; set; } = new();

    public List<PlanAction> Actions { get; set; } = new();
}

public class PlanAction
{
    public string Name { get; set; }

    public string ActionType { get; set; }

    public Dictionary<string, string> Properties { get; set; } = new();

    /// <summary>Set when the action deploys the published package: the applier adds the built-in feed and the release selects the version.</summary>
    public PlanPackageReference Package { get; set; }
}

public class PlanPackageReference
{
    public string PackageId { get; set; }
}

/// <summary>
/// A value the person publishing has to give for the environment they publish to. Publishing stores it as a project variable scoped to that environment
/// (<see cref="PlanInputVariables.Name"/>), which the plan's scripts read at deploy time, so one process serves every environment with its own value.
/// </summary>
public class PlanInput
{
    public string Name { get; set; }

    public string Description { get; set; }

    public PlanInputType Type { get; set; }

    /// <summary>The value is a secret: a preview or a confirmation only says it is set.</summary>
    public bool Secret { get; set; }

    /// <summary>The value may be left empty; the description says what empty means. Left out of an answer when false, so plans and answers made before it existed are unchanged.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Optional { get; set; }
}

public enum PlanInputType
{
    TcpPort = 1,

    /// <summary>A container image reference (<c>registry/name:tag</c> or <c>@sha256:</c> digest) the target's container runtime pulls.</summary>
    ContainerImage = 2,

    /// <summary>A Kubernetes namespace name: a DNS-1123 label of at most 63 lowercase letters, digits and dashes.</summary>
    KubernetesNamespace = 3,

    /// <summary>The path of an HTTP request, starting with a slash (one is added when it is missing).</summary>
    HttpPath = 4,

    /// <summary>The absolute path of a folder in the app's container, one its files are kept in. Never a folder of the server.</summary>
    ContainerFolder = 5,

    /// <summary>One of <see cref="AppDatabaseKinds"/>.</summary>
    DatabaseKind = 6,

    /// <summary>The name of a variable of the app: letters, digits and underscores, not starting with a digit.</summary>
    VariableName = 7
}

/// <summary>The names recipes declare their inputs under.</summary>
public static class PlanInputNames
{
    public const string HostPort = "hostPort";

    public const string ContainerPort = "containerPort";

    public const string HealthPath = "healthPath";

    public const string KeepFolder = "keepFolder";

    public const string Database = "database";

    public const string DatabaseVariable = "databaseVariable";

    public const string Image = "image";

    public const string Namespace = "namespace";
}

/// <summary>The databases Squid can make for an app.</summary>
public static class AppDatabaseKinds
{
    public const string PostgreSql = "postgresql";
}

/// <summary>The project variable an input is stored in.</summary>
public static class PlanInputVariables
{
    public const string Prefix = "Squid.Publish.Input.";

    public static string Name(string input) => Prefix + input;
}

/// <summary>The project variables that hold a published app's own variables: the app's container gets each one under the rest of its name.</summary>
public static class AppVariableNames
{
    public const string Prefix = "Squid.Publish.Env.";

    /// <summary>Those of one part of the app only: the part's name and a dot come next, and a part's name has no dot.</summary>
    public const string PartPrefix = "Squid.Publish.PartEnv.";

    public static string Name(string variable, string part = null) => part == null ? Prefix + variable : $"{PartPrefix}{part}.{variable}";

    /// <summary>What <see cref="Name"/> made the name from, or a null variable when it is no variable of an app. Case does not matter in a variable's name, so a part written <c>API</c> on the Variables page is the part <c>api</c>.</summary>
    public static (string Part, string Variable) Parse(string name)
    {
        if (After(name, Prefix) is { } variable) return (null, variable);

        var rest = After(name, PartPrefix);
        var dot = rest?.IndexOf('.') ?? -1;

        return dot > 0 && dot < rest.Length - 1 ? (rest[..dot].ToLowerInvariant(), rest[(dot + 1)..]) : (null, null);
    }

    private static string After(string name, string prefix) => name.Length > prefix.Length && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) ? name[prefix.Length..] : null;
}
