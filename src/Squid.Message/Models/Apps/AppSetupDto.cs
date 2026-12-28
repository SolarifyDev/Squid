using Squid.Message.Enums.Apps;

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

    public string Version { get; set; }

    /// <summary>The server asked for; null for a new version, which stays where the app runs.</summary>
    public int? MachineId { get; set; }

    public AppSetupStatus Status { get; set; }

    public AppSetupStep Step { get; set; }

    /// <summary>The deployment's task, whose steps and log can be followed by whoever may read tasks; null before there is one.</summary>
    public int? TaskId { get; set; }

    public int? DeploymentId { get; set; }

    /// <summary>Why it did not succeed: one of <see cref="AppSetupResultCodes"/> or <see cref="Publishing.PublishFailureCodes"/>.</summary>
    public string ResultCode { get; set; }

    /// <summary>The fact behind the code, in words or as the value the recipe reported.</summary>
    public string ResultDetail { get; set; }

    /// <summary>What has to happen for the app to be online, in order. A page shows these as they come and leaves out a code it does not know.</summary>
    public List<AppSetupItemDto> Items { get; set; } = [];

    public DateTimeOffset CreatedDate { get; set; }

    public DateTimeOffset? FinishedDate { get; set; }
}

/// <summary>Why a run ended without its deployment having failed. A failed deployment gives one of <see cref="Publishing.PublishFailureCodes"/>.</summary>
public static class AppSetupResultCodes
{
    /// <summary>Publishing refused it; the detail is what the same publish answers when it is sent directly.</summary>
    public const string Refused = "refused";

    /// <summary>Values that look private would become public and no person has confirmed them; the detail names them.</summary>
    public const string PublicValuesNotConfirmed = "public_values_not_confirmed";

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
