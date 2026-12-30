using Squid.Message.Enums.Account;
using Squid.Message.Enums.AiAgents;

namespace Squid.Message.Models.AiAgents;

/// <summary>
/// What an AI agent needs to know before it acts: which contract it talks to (<see cref="AgentContractVersion"/>, the server version and public
/// URL, so one instance can be told from another), who it is calling as, the spaces it can work in with each one's agent policy, and the space
/// its <c>X-Space-Id</c> header names when the caller is a member of it.
/// </summary>
public class AgentContextDto
{
    /// <summary>
    /// The version of the agent contract (context, operation search and description, the MCP tools) this server speaks. Raised when the contract
    /// grows by something a skill relies on, so a skill checks it is at least the version that added what it uses (<see cref="ContractChanges"/>).
    /// </summary>
    public const int CurrentContractVersion = 7;

    /// <summary>
    /// What each contract version added, by version: the MCP tools (by name) and the features agents rely on. A version is never edited once a
    /// server shipped it; a new tool goes into a new version.
    /// </summary>
    public static readonly IReadOnlyDictionary<int, IReadOnlyList<string>> ContractChanges = new Dictionary<int, IReadOnlyList<string>>
    {
        [1] =
        [
            "squid_get_context", "squid_search_operations", "squid_describe_operation", "squid_call_read", "squid_preview_plan", "squid_apply_plan",
            "squid_list_projects", "squid_list_environments", "squid_list_targets", "squid_get_task", "squid_get_task_log",
            "squid_plan_create_project", "squid_plan_create_release", "squid_plan_deploy"
        ],
        [2] =
        [
            "squid_prepare_package_upload", "squid_wait_task", "squid_list_step_types", "squid_describe_step_type", "squid_recommend_recipes", "squid_plan_publish",
            "secret slots: {\"$secret\": …} in plan arguments, secretsNeeded and previewAgainWith",
            "commonProperties on a described step type",
            "path (a camelCase JSON pointer) on fieldErrors, blockers and warnings over MCP",
            "pageUrl on squid_prepare_package_upload: the upload page a person opens when the agent has no shell"
        ],
        [3] =
        [
            "squid_plan_enroll_target",
            "releases from a projectId alone on squid_plan_create_release: the default channel, the next version and each package step's version are worked out and previewed (rich and details); selectedPackages only pins versions",
            "defaultChannelId on a project read; version filter on the release list",
            "squid_describe_resource_type",
            "account credentials secret per field: plain fields (user names, ids) take values, only secret fields take {\"$secret\": …}",
            "squid_wait_upload",
            "mode \"page\" on squid_prepare_package_upload: no sizeBytes or sha256, the person who asked uploads on the page, signed in, and it measures the file",
            "ticketId on squid_prepare_package_upload and the upload ticket status read (pending, uploaded with the stored version, failed)",
            "environmentId on squid_recommend_recipes: each recipe lists the actionTypes and targetKinds it produces and says runsInEnvironment (environmentMismatch says why not); those that run there come first, and nextStep names the recipe and its inputs",
            "the kubernetes-containers recipe: a Dockerfile app as a Kubernetes containers step (and a Service when its port is known) on Kubernetes API or agent targets, from an image input the agent builds and pushes to a registry, and an optional namespace input (empty: the target's own namespace)",
            "RecipeTargetMismatch blocker on squid_plan_publish: the recipe runs on none of the target kinds the publish deploys to; the message names a recipe that does",
            "secrets masked in every answer to an AI agent (REST and MCP), a value it must act on (a plan token) excepted; a new API key comes as revealUrl, the page where the person views it once",
            "squid_list_interruptions",
            "steps on squid_wait_task and squid_get_task: each started step's status, start and end, targets and error",
            "promptedVariables on a deployment preview, the PromptedVariableMissing blocker, and sensitiveFormValues on a deployment, which takes {\"$secret\": …}",
            "instructions, options and responsibleTeams on a task's interruptions"
        ],
        [4] =
        [
            "squid_list_releases",
            "releaseVersion on squid_plan_deploy: the version the user named; the deployment is refused (ReleaseVersionMismatch) when releaseId is a release of another version, and the message names the release of that version"
        ],
        [5] =
        [
            "squid_wait_upgrade", "squid_wait_import",
            "previousStartedAt on an upgrade that was sent: afterStartedAt of squid_wait_upgrade"
        ],
        [6] =
        [
            "squid_prepare_app_upload"
        ],
        [7] =
        [
            "squid_list_triggers",
            "squid_plan_create_trigger",
            "squid_list_project_trigger_types",
            "squid_describe_project_trigger_type",
            "Git repository discovery with ProjectTrigger_GetGitTriggerSources and GitRepository triggers on squid_plan_create_trigger",
            "ExternalFeed package reference discovery with DeploymentProcess_GetPackageReferences and catalog descriptors for all four trigger types",
            "rich plan previews, protected-environment detection, drift stamping and confirmation details for project triggers"
        ]
    };

    public int AgentContractVersion { get; set; }

    public string ServerVersion { get; set; }

    /// <summary>The server's public URL as configured; empty when none is.</summary>
    public string ServerUrl { get; set; }

    public AgentCallerDto Caller { get; set; }

    /// <summary>The space the request's <c>X-Space-Id</c> header names, when it is one of <see cref="Spaces"/>; null otherwise.</summary>
    public int? DefaultSpaceId { get; set; }

    public List<AgentSpaceDto> Spaces { get; set; } = new();
}

/// <summary>Who the call is made as: the user, the API key that authenticated it (none for a session), and how the server classifies the call.</summary>
public class AgentCallerDto
{
    public int? UserId { get; set; }

    public string UserName { get; set; }

    public int? ApiKeyId { get; set; }

    public ApiKeyKind? ApiKeyKind { get; set; }

    public CallerOrigin Origin { get; set; }
}

/// <summary>A space the caller is a member of, and what AI agents may do in it now.</summary>
public class AgentSpaceDto
{
    public int Id { get; set; }

    public string Name { get; set; }

    public string Slug { get; set; }

    public SpaceAgentPolicyDto Policy { get; set; }
}
