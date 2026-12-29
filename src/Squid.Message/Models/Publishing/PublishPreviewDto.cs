using System.Text.Json.Serialization;

namespace Squid.Message.Models.Publishing;

/// <summary>
/// What publishing a package version would do, found without writing anything: the package and recipe, the project it uses or creates, what happens to its
/// deployment process and the steps that process holds, the inputs kept for the environment, the release it uses or creates, and the deployment it starts.
/// </summary>
public class PublishPreviewDto
{
    public string PackageId { get; set; }

    public string Version { get; set; }

    public string RecipeKind { get; set; }

    public PublishPreviewProjectDto Project { get; set; }

    public PublishProcessChange Process { get; set; }

    public List<PublishPreviewStepDto> Steps { get; set; } = new();

    /// <summary>The validated value of every input the recipe asked for, by input name, kept for the environment published to.</summary>
    public Dictionary<string, string> Inputs { get; set; } = new();

    /// <summary>What happens to each of the app's own variables the request names, without their values.</summary>
    public List<PublishPreviewVariableDto> Variables { get; set; } = new();

    /// <summary>What happens to each of the app's parts; left out for an app that is one program and never had any.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<PublishPreviewPartDto> Parts { get; set; }

    /// <summary>Variables stored for parts the app gets back or no longer has; left out when there are none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<PublishPreviewStoredVariableDto> StoredPartVariables { get; set; }

    /// <summary>How Squid builds the project, when the recipe writes the Dockerfile itself; left out otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BuildDescription Build { get; set; }

    /// <summary>What becomes of the files the app keeps; left out for an app that keeps none and did not before.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PublishPreviewKeptFilesDto KeptFiles { get; set; }

    /// <summary>The database Squid makes for the app; left out when there is nothing to say about one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PublishPreviewDatabaseDto Database { get; set; }

    /// <summary>The package's scripts this publish is the first to leave out. Null when there is nothing to say: the package has none, the app was asked before, or the version has a release already.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PublishPreviewPackageScriptsDto PackageScripts { get; set; }

    /// <summary>The steps a person changed and what becomes of them; left out when there are none, or when this publish does not touch them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PublishPreviewChangedStepsDto ChangedSteps { get; set; }

    public PublishPreviewReleaseDto Release { get; set; }

    public PublishPreviewDeploymentDto Deployment { get; set; }

    /// <summary>
    /// A digest of everything the preview found (the project and its last change, the process, the release and its last change, the targets): a plan of the
    /// publish is bound to it, so a change to any of them between the preview and the apply makes the apply refuse as drifted. Never sent to a client.
    /// </summary>
    [JsonIgnore]
    public string StateStamp { get; set; }
}

public class PublishPreviewPackageScriptsDto
{
    public List<string> Files { get; set; } = new();

    /// <summary>The app's steps as they are now run such scripts, so an app that relies on them behaves differently after this publish.</summary>
    public bool RanBefore { get; set; }
}

public class PublishPreviewProjectDto
{
    /// <summary>Null when the project is created.</summary>
    public int? Id { get; set; }

    public string Name { get; set; }

    public bool IsNew { get; set; }
}

/// <summary>
/// One step of the project's process once publishing is done, in order, one per action: where it comes from, its action type (and that type's display name),
/// roles, the package it deploys and its properties (a script shown by its size, a secret or an undeclared key only as set).
/// </summary>
public class PublishPreviewStepDto
{
    public string Name { get; set; }

    public PublishStepSource Source { get; set; }

    public string ActionType { get; set; }

    public string ActionTypeName { get; set; }

    public List<string> TargetRoles { get; set; } = new();

    /// <summary>The package the step deploys; null for a step that deploys none.</summary>
    public string PackageId { get; set; }

    public Dictionary<string, string> Properties { get; set; } = new();
}

public class PublishPreviewReleaseDto
{
    /// <summary>Null when the release is created.</summary>
    public int? Id { get; set; }

    public string Version { get; set; }

    public bool IsNew { get; set; }

    /// <summary>The existing release's variable snapshot is taken again, because an input's value for the environment changes.</summary>
    public bool RefreshesVariables { get; set; }

    /// <summary>For an existing release: the steps of the process it was saved with, as its deployment would run them (a skipped one says why). Empty for a new release, which takes the process above.</summary>
    public List<string> Steps { get; set; } = new();
}

/// <summary>The deployment publishing starts: the environment, the roles its steps run on and the enabled targets there that hold one of them.</summary>
public class PublishPreviewDeploymentDto
{
    public int EnvironmentId { get; set; }

    public string EnvironmentName { get; set; }

    public List<string> TargetRoles { get; set; } = new();

    public List<string> Targets { get; set; } = new();
}

/// <summary>What publishing does to the project's deployment process.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PublishProcessChange
{
    /// <summary>The project is created, with the recipe's steps.</summary>
    Create = 1,

    /// <summary>The steps publishing owns are rebuilt because the recipe's plan changed; steps a person added are kept.</summary>
    Rebuild = 2,

    /// <summary>The process is left as it is: the plan is unchanged, or this version has a release, which deploys with the process it was made with.</summary>
    Keep = 3
}

/// <summary>Where a step of the process after publishing comes from.</summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PublishStepSource
{
    /// <summary>Created now from the recipe's plan.</summary>
    Recipe = 1,

    /// <summary>A step publishing created before, left as it is.</summary>
    Publishing = 2,

    /// <summary>A step a person added to the process, kept where it is.</summary>
    Person = 3
}

public class PublishPreviewChangedStepsDto
{
    /// <summary>All the steps Squid made. Which of them was changed cannot be told.</summary>
    public IReadOnlyList<string> Names { get; set; } = [];

    /// <summary>One of <see cref="PublishStepsAnswers"/>.</summary>
    public string Answer { get; set; }
}

/// <summary>The folder an app keeps from version to version, before and after a publish.</summary>
public class PublishPreviewKeptFilesDto
{
    /// <summary>The folder whose files the new version gets; null when it keeps none any more.</summary>
    public string Folder { get; set; }

    /// <summary>The folder kept until now; null when there was none. Files of another folder than <see cref="Folder"/> stay on the server, and the app no longer has them.</summary>
    public string FolderBefore { get; set; }

    /// <summary>A folder with more than this is not copied while the app is offline; the publish stops before that.</summary>
    public int LimitMegabytes { get; set; }

    /// <summary>The servers that have the files of <see cref="Folder"/>, when none of the targets does: the deployment stops there and changes nothing. Null when there is nothing to say.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string> OnlyOnServers { get; set; }

    /// <summary>The app seems to write files while it runs, and nobody has said yet whether they are to be kept. Null otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PublishPreviewWrittenFilesDto Written { get; set; }
}

public class PublishPreviewDatabaseDto
{
    /// <summary>One of <see cref="AppDatabaseKinds"/>; null when the app gets none.</summary>
    public string Kind { get; set; }

    /// <summary>What it had until now; null when it had none. Its data stays on the server when <see cref="Kind"/> is null.</summary>
    public string KindBefore { get; set; }

    /// <summary>The variables the app finds it with.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string> Variables { get; set; }

    /// <summary>The server that has the data, when none of the targets does: the deployment stops there and changes nothing. Null when there is nothing to say.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string OnlyOnServer { get; set; }

    /// <summary>What the project changes its tables with. The new version does that before it replaces the running one, which goes on with the changed tables, and going back does not undo it. Null when none was found.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Migrations { get; set; }

    /// <summary>The project uses a database Squid can make, and nobody has said yet where the app gets one. Null otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PublishPreviewNeededDatabaseDto Needed { get; set; }
}

/// <summary>Where a package shows that its app needs a database.</summary>
public class PublishPreviewNeededDatabaseDto
{
    public string Kind { get; set; }

    /// <summary>The file of the package that shows it.</summary>
    public string File { get; set; }

    /// <summary>The variable the app would get the address in.</summary>
    public string Variable { get; set; }
}

/// <summary>Where a package shows that its app writes files.</summary>
public class PublishPreviewWrittenFilesDto
{
    /// <summary>The first file of the package that shows it.</summary>
    public string File { get; set; }

    /// <summary>The folders it names, some relative to the project; can be empty.</summary>
    public List<string> Folders { get; set; }
}
