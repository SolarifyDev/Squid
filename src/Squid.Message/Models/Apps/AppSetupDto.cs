using System.Text.Json.Serialization;
using Squid.Message.Enums.Apps;
using Squid.Message.Models.Publishing;

namespace Squid.Message.Models.Apps;

/// <summary>One publish of an app that goes on without the page that started it: what it publishes, how far it is and how it ended.</summary>
public class AppSetupDto
{
    public int Id { get; set; }

    /// <summary>The app; null while a new app has none yet.</summary>
    public int? ProjectId { get; set; }

    /// <summary>The name asked for a new app; null for its package id, and for a new version.</summary>
    public string Name { get; set; }

    public string PackageId { get; set; }

    /// <summary>Null while a run from a repository has not fetched it yet.</summary>
    public string Version { get; set; }

    /// <summary>The version whose files are published again as <see cref="Version"/>, because what was published as that one stays as it is and has not all that was asked for now; left out otherwise.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string CopiedFrom { get; set; }

    /// <summary>The repository it publishes from; null for a package that was uploaded.</summary>
    public AppSetupSourceDto Source { get; set; }

    /// <summary>The server asked for; null for a new version, which stays where the app runs.</summary>
    public int? MachineId { get; set; }

    /// <summary>Whether variables were given, changed or taken away with it. Which ones is never said, and they are gone once it is over, so whoever publishes again has to give them again. Left out when that is not known.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HadVariables { get; set; }

    /// <summary>The parts it was started with, so that it can be started again with them; empty when the app was to be one program again, left out when nothing was said.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AppPart> Parts { get; set; }

    public AppSetupStatus Status { get; set; }

    public AppSetupStep Step { get; set; }

    /// <summary>The deployment's task, whose steps and log can be followed by whoever may read tasks; null before there is one.</summary>
    public int? TaskId { get; set; }

    public int? DeploymentId { get; set; }

    /// <summary>Why it did not succeed: one of <see cref="AppSetupResultCodes"/> or <see cref="Publishing.PublishFailureCodes"/>.</summary>
    public string ResultCode { get; set; }

    /// <summary>The fact behind the code, in words or as the value the recipe reported.</summary>
    public string ResultDetail { get; set; }

    /// <summary>What helps now, for whoever may publish the app; left out for a run that did not fail, and once the app was published again after it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PublishHelpDto Help { get; set; }

    /// <summary>What has to happen for the app to be online, in order. A page shows these as they come and leaves out a code it does not know.</summary>
    public List<AppSetupItemDto> Items { get; set; } = [];

    /// <summary>What Squid itself changed to publish again, in order; left out when it changed nothing.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<AppSetupRepairDto> Repairs { get; set; }

    public DateTimeOffset CreatedDate { get; set; }

    public DateTimeOffset? FinishedDate { get; set; }
}

/// <summary>One thing Squid changed after a publish failed, and why.</summary>
public class AppSetupRepairDto
{
    /// <summary>Why the publish before failed: one of <see cref="Publishing.PublishFailureCodes"/>.</summary>
    public string Code { get; set; }

    /// <summary>What was changed: one of <see cref="AppSetupRepairs"/>. A page leaves out one it does not know.</summary>
    public string Changed { get; set; }

    public string From { get; set; }

    public string To { get; set; }
}

/// <summary>What Squid may change by itself to publish again.</summary>
public static class AppSetupRepairs
{
    /// <summary>The port the app listens on inside its container. Where it is reached does not change.</summary>
    public const string ContainerPort = "container_port";
}

/// <summary>Why a run ended without its deployment having failed. A failed deployment gives one of <see cref="Publishing.PublishFailureCodes"/>.</summary>
public static class AppSetupResultCodes
{
    /// <summary>Publishing refused it; the detail is what the same publish answers when it is sent directly.</summary>
    public const string Refused = "refused";

    /// <summary>Values that look private would become public and no person has confirmed them; the detail names them.</summary>
    public const string PublicValuesNotConfirmed = "public_values_not_confirmed";

    /// <summary>The package has scripts an app never runs, and nobody agreed to that yet; the detail names the files, separated by ", ". Starting it again with <c>withoutPackageScripts</c> agrees.</summary>
    public const string PackageScriptsNotRun = "package_scripts_not_run";

    /// <summary>A person changed the app's steps, and this version would replace them; the detail names the steps, separated by ", ". <c>GET apps/{projectId}/steps</c> says more, and starting it again with <c>steps</c> decides it.</summary>
    public const string StepsChangedByHand = "steps_changed_by_hand";

    /// <summary>The version was published before without what is asked for now, and that stays as it is; the detail is one of <see cref="Publishing.ReleaseSettings"/>. A run publishes the same files as a new version instead, so it ends with this only when that one has a release already too.</summary>
    public const string ReleaseWithoutSettings = "release_without_settings";

    /// <summary>What it was to publish could not be fetched, or there is nothing in it; the detail says why, in words for the person.</summary>
    public const string SourceUnusable = "source_unusable";

    /// <summary>The repository does not exist or is private, which hosts do not tell apart, and Squid has no access token for it.</summary>
    public const string SourceNeedsToken = "source_needs_token";

    /// <summary>The host did not accept the access token for this repository, or Squid can no longer read the one it kept.</summary>
    public const string SourceTokenRefused = "source_token_refused";

    /// <summary>Squid itself failed in a way that trying again does not help; what happened is in its log.</summary>
    public const string UnexpectedError = "unexpected_error";

    /// <summary>The person who started it may no longer do so: a role, the account, the sign-in or the API key ended.</summary>
    public const string AccessLost = "access_lost";

    /// <summary>Somebody published the app meanwhile; the run never publishes over it.</summary>
    public const string Superseded = "superseded";

    /// <summary>It did not get to publish within a day.</summary>
    public const string Expired = "expired";

    /// <summary>The server working on it stopped or failed too often.</summary>
    public const string Interrupted = "interrupted";

    /// <summary>The app, its space or the deployment is gone.</summary>
    public const string AppDeleted = "app_deleted";
}
