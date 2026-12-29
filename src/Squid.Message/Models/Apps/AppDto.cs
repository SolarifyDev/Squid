using System.Text.Json.Serialization;
using Squid.Message.Models.Publishing;

namespace Squid.Message.Models.Apps;

/// <summary>A published app in the words of someone who only wants it online: is it up, where, and what is wrong.</summary>
public class AppDto
{
    public int ProjectId { get; set; }

    public string Name { get; set; }

    /// <summary>Its project's slug, for opening the project itself.</summary>
    public string Slug { get; set; }

    /// <summary>The recipe it is made with, such as <c>dockerfile</c> or <c>static-site</c>.</summary>
    public string Kind { get; set; }

    /// <summary>The built-in package its versions are pushed as.</summary>
    public string PackageId { get; set; }

    public AppStatus Status { get; set; }

    /// <summary>Where it answers, as <c>http://host:port</c>; null when it is not known. It can be one only the server's own network reaches.</summary>
    public string Address { get; set; }

    /// <summary>The version that is online; null when none is.</summary>
    public string Version { get; set; }

    /// <summary>The servers it runs on. Empty for one published by role, which runs on every target of its roles, and for servers the caller may not see.</summary>
    public List<AppServerRefDto> Servers { get; set; } = new();

    /// <summary>Why it needs attention or never came online; null when nothing is wrong.</summary>
    public AppProblemDto Problem { get; set; }

    /// <summary>When its last publish was asked for.</summary>
    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>The environment its last publish went to.</summary>
    public int? EnvironmentId { get; set; }

    /// <summary>Whether a new version can be published here. An app made with the Kubernetes recipe needs an image, so it is published from its project.</summary>
    public bool CanPublish { get; set; }
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum AppStatus
{
    /// <summary>The last publish worked and its server can be reached.</summary>
    Online = 0,

    /// <summary>A publish is queued or running.</summary>
    Publishing = 1,

    /// <summary>A version is online, but the last publish failed, waits for someone, or the server cannot be reached.</summary>
    NeedsAttention = 2,

    /// <summary>No version ever came online.</summary>
    NotOnline = 3
}

public class AppServerRefDto
{
    public int Id { get; set; }

    public string Name { get; set; }
}

public class AppProblemDto
{
    /// <summary>One of <c>PublishFailureCodes</c>, or one of <see cref="AppProblemCodes"/>.</summary>
    public string Code { get; set; }

    /// <summary>The fact behind the code, where it has one (a port, a status, an exit code).</summary>
    public string Detail { get; set; }

    /// <summary>The version it is about; null when it is about the server.</summary>
    public string Version { get; set; }

    /// <summary>What helps now, for whoever may publish the app; left out for an older publish.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PublishHelpDto Help { get; set; }
}

public static class AppProblemCodes
{
    public const string ServerUnreachable = "server_unreachable";
    public const string Waiting = "waiting";
    public const string Cancelled = "cancelled";
    public const string TimedOut = "timed_out";
}

/// <summary>Why a version cannot be uploaded through an app.</summary>
public static class AppUploadRefusals
{
    /// <summary>The steps publishing made do not name exactly the one built-in package the app is known by.</summary>
    public const string NoSinglePackage = "no_single_package";

    /// <summary>Something else in the space uses the package too. It is not said what: the caller may not be allowed to see it.</summary>
    public const string UsedElsewhere = "used_elsewhere";
}

public class AppDetailDto : AppDto
{
    /// <summary>Whether the caller may upload a new version here now (<c>POST apps/{projectId}/versions</c>); left out when not.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CanUpload { get; set; }

    /// <summary>Why nobody can upload a version here, one of <see cref="AppUploadRefusals"/>; left out when somebody can, and for a caller who may not change the app.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string UploadRefusal { get; set; }

    /// <summary>The task of the last publish, for its progress and log.</summary>
    public int? LastTaskId { get; set; }

    /// <summary>The port given for the app; null when its package's own is used.</summary>
    public int? ContainerPort { get; set; }

    /// <summary>The page given to check it by; null when its package's own is used.</summary>
    public string HealthPath { get; set; }

    /// <summary>The folder whose files go along to its next versions, as its path in the container. Empty when somebody said that it keeps none, left out when nobody said.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string KeepFolder { get; set; }

    /// <summary>The kind of database Squid made for it. Empty when somebody said that it gets none any more, left out when nobody said.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Database { get; set; }

    /// <summary>The variable it has the address of that database in.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string DatabaseVariable { get; set; }

    /// <summary>Its publishes in this environment, newest first, up to a fixed number.</summary>
    public List<AppVersionDto> Versions { get; set; } = new();
}

public class AppVersionDto
{
    public int ReleaseId { get; set; }

    public int DeploymentId { get; set; }

    public int? TaskId { get; set; }

    public string Version { get; set; }

    /// <summary>The state of its deployment task, as in <c>TaskState</c>.</summary>
    public string State { get; set; }

    public DateTimeOffset At { get; set; }

    public bool IsOnline { get; set; }

    /// <summary>Whether going back to it is possible: it was online before and is not now, and the caller sees every server it would go to. It is a rollback (<c>POST deployments/rollback</c>) to its release, on the app's servers.</summary>
    public bool CanGoBackTo { get; set; }

    public AppProblemDto Problem { get; set; }

    /// <summary>SHA-256 of the version's file as it is now, lower-case hex: named when the version is published again, it is this file or none. Left out when it is not known.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string PackageSha256 { get; set; }

    /// <summary>Where the version came from; left out when it is not known.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AppVersionOriginDto Origin { get; set; }
}

public class AppVersionOriginDto
{
    /// <summary>One of <c>PackageOriginKinds</c>.</summary>
    public string Kind { get; set; }

    /// <summary>The name of who sent it; left out when that person is gone or Squid did it itself.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string UploadedBy { get; set; }

    /// <summary>The repository Squid fetched it from; left out, with the two below, for a file somebody sent.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Repository { get; set; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Reference { get; set; }

    /// <summary>The folder of the repository; left out for all of it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Folder { get; set; }

    /// <summary>The commit it was built from; left out when none was given.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Commit { get; set; }
}

public class AppServerDto
{
    public int Id { get; set; }

    public string Name { get; set; }

    public bool Available { get; set; }

    /// <summary>Why it cannot be chosen, in plain words; null when it can.</summary>
    public string Reason { get; set; }
}
