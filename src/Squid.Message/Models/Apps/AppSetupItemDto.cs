using Squid.Message.Enums.Apps;

namespace Squid.Message.Models.Apps;

/// <summary>One thing that has to happen for an app to be online, how far it is, and what a person can do about it now.</summary>
public class AppSetupItemDto
{
    /// <summary>One of <see cref="AppSetupItemCodes"/>.</summary>
    public string Code { get; set; }

    public AppSetupItemState State { get; set; }

    /// <summary>What can be done now, each one of <see cref="AppSetupItemActions"/>; empty when there is nothing. The same for everybody: each action asks for its own permission.</summary>
    public List<string> Actions { get; set; } = [];
}

public static class AppSetupItemCodes
{
    /// <summary>What is published is fetched from the repository and stored. Only for a run that has a source.</summary>
    public const string Fetch = "fetch";

    /// <summary>The package is checked and the app, its release and its deployment are made.</summary>
    public const string Prepare = "prepare";

    /// <summary>The deployment runs on the server; its steps are those of the run's task.</summary>
    public const string Deploy = "deploy";
}

public static class AppSetupItemActions
{
    /// <summary>Stop the run: <c>POST /api/v2/apps/setups/{setupId}/cancellation</c>.</summary>
    public const string Cancel = "cancel";

    /// <summary>Open the run's task, where somebody has to continue or stop the deployment. Until then the run stays open, and no other version of the package can be published.</summary>
    public const string OpenTask = "open_task";
}
