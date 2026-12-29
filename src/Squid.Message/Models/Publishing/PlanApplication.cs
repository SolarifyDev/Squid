namespace Squid.Message.Models.Publishing;

/// <summary>What the template applier needs to turn a plan into a project and a deployment process.</summary>
public class PlanApplication
{
    public int SpaceId { get; set; }

    public int FeedId { get; set; }

    /// <summary>The environment the app is deployed to now; the default lifecycle of a new project is one that lists it.</summary>
    public int EnvironmentId { get; set; }

    public string PackageId { get; set; }

    /// <summary>The project the plan has to be applied to: when the package's project is another one, or is gone, the plan is refused. Null: the package's project, or a new one.</summary>
    public int? ProjectId { get; set; }

    /// <summary>The version being published. When the project already has a release of it, the process is left as that release was made with it.</summary>
    public string PackageVersion { get; set; }

    public string RecipeKind { get; set; }

    public string ProjectName { get; set; }

    public int? ProjectGroupId { get; set; }

    public int? LifecycleId { get; set; }

    public DeploymentPlan Plan { get; set; }

    /// <summary>The app's parts, kept with the project (see <see cref="RecipeRenderContext.Parts"/>). A list that changed rebuilds the steps publishing owns.</summary>
    public IReadOnlyList<AppPart> Parts { get; set; }

    /// <summary>The SHA-256 of the Dockerfile the app was given, kept with the project; the text itself is in the plan's steps. Null: the app never had one. Empty: it had one, and has none now.</summary>
    public string DockerfileSha256 { get; set; }

    /// <summary>What the app is built with, kept with the project (see <see cref="RecipeRenderContext.RuntimeBefore"/>). Null: Squid does not build it.</summary>
    public string Runtime { get; set; }

    /// <summary>The steps publishing owns are rebuilt although the plan did not change, because a person's edit took something out of them this publish has to have.</summary>
    public bool RebuildSteps { get; set; }

    /// <summary>The steps publishing owns stay as a person changed them, whatever the plan says, and the project remembers it.</summary>
    public bool KeepSteps { get; set; }

    /// <summary>What a person changed and nobody has decided about yet: the plan is refused where it would replace these steps. Null: they may be replaced.</summary>
    public ChangedSteps ChangedSteps { get; set; }

    /// <summary>The validated values of the plan's inputs, by input name, for <see cref="EnvironmentId"/>.</summary>
    public Dictionary<string, string> InputValues { get; set; } = new();
}

public class AppliedPlan
{
    public int ProjectId { get; set; }

    public int ChannelId { get; set; }

    public int VariableSetId { get; set; }

    public bool ProjectCreated { get; set; }

    /// <summary>True when an existing project's process was rebuilt because the plan changed; false when it was left as it was, and for a project just created.</summary>
    public bool ProcessUpdated { get; set; }

    /// <summary>True when an input value was added or changed for the environment, so a release made earlier holds an outdated variable snapshot.</summary>
    public bool InputsChanged { get; set; }

    /// <summary>The names of the actions that deploy the package: what a release's selected package refers to.</summary>
    public List<string> PackageActionNames { get; set; } = new();
}

/// <summary>What applying a plan would do, found without writing anything (the preview of <see cref="PlanApplication"/>).</summary>
public class PlanApplicationPreview
{
    /// <summary>Null when the project would be created.</summary>
    public int? ProjectId { get; set; }

    public string ProjectName { get; set; }

    public bool ProjectCreated { get; set; }

    /// <summary>The lifecycle the created project would get; null for an existing project (its channel or the project names it).</summary>
    public int? LifecycleId { get; set; }

    /// <summary>The default channel of the existing project; null when the project would be created.</summary>
    public int? ChannelId { get; set; }

    public PublishProcessChange Process { get; set; }

    /// <summary>The plan as it would be applied: with the roles the project's steps already target, when it has some.</summary>
    public DeploymentPlan Plan { get; set; }

    /// <summary>The steps of the existing project's process now, in order; empty for a project that would be created.</summary>
    public List<ExistingProcessStep> ExistingSteps { get; set; } = new();

    /// <summary>When the existing project last changed; null for a project that would be created.</summary>
    public DateTimeOffset? ProjectLastModified { get; set; }

    /// <summary>An input's value for the environment differs from the one stored, so it would be written (and a release of this version would get its variables again).</summary>
    public bool InputsChanged { get; set; }
}

/// <summary>One step of an existing process, as the publish preview needs it: whether publishing owns it, and the roles it targets.</summary>
public class ExistingProcessStep
{
    public int Id { get; set; }

    public int Order { get; set; }

    public bool Owned { get; set; }

    public List<string> TargetRoles { get; set; } = new();
}
