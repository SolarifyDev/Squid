using System.Text.Json.Serialization;

namespace Squid.Message.Models.Publishing;

/// <summary>What can be done about a publish that did not work, as data: a page makes its buttons from it, an agent reads its next step. It says what helps, not what the caller may do.</summary>
public class PublishHelpDto
{
    /// <summary>What to do, the best first: some of <see cref="PublishHelpActions"/>. Never empty. A page leaves out one it does not know.</summary>
    public List<string> Actions { get; set; } = [];

    /// <summary>The fields of the publish that <see cref="PublishHelpActions.ChangeField"/> or <see cref="PublishHelpActions.Answer"/> is about, by their names in the request; left out when there are none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string> Fields { get; set; }

    /// <summary>What Squid itself can change to publish again, as in a run's repairs; left out when there is nothing.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string Repair { get; set; }

    /// <summary>Who has to do something first: one of <see cref="PublishHelpWho"/>.</summary>
    public string Who { get; set; }
}

public static class PublishHelpActions
{
    /// <summary>Publish the same again.</summary>
    public const string Retry = "retry";

    /// <summary>Publish again with another value in one of the fields.</summary>
    public const string ChangeField = "change_field";

    /// <summary>The project itself has to change, and is then published as a new version.</summary>
    public const string NewVersion = "new_version";

    /// <summary>Publish again with the answer to what was asked, in the field.</summary>
    public const string Answer = "answer";

    /// <summary>Read what the app or its build wrote.</summary>
    public const string OpenLog = "open_log";

    /// <summary>Ask the AI model an administrator set up what the output says. Only in the answer about one app or one run, never in a list, and only where a model can be asked.</summary>
    public const string AskAi = "ask_ai";

    /// <summary>See the project's own pages, where more can be set or decided.</summary>
    public const string OpenDeploy = "open_deploy";

    public const string AskAdmin = "ask_admin";

    /// <summary>Publish it as an app of its own.</summary>
    public const string NewApp = "new_app";
}

public static class PublishHelpWho
{
    /// <summary>Whoever publishes the app, who need not be the one who reads this.</summary>
    public const string Publisher = "publisher";

    /// <summary>Whoever looks after the server: something has to be done there before trying again can help.</summary>
    public const string Server = "server";

    /// <summary>An administrator of Squid or of the space.</summary>
    public const string Administrator = "administrator";
}

/// <summary>Why publishing refused, where the codes of a plan have no word of their own for it.</summary>
public static class PublishRefusalReasons
{
    /// <summary>The name of the new app is taken.</summary>
    public const string NameTaken = "name_taken";

    /// <summary>The space has no project group, or no lifecycle an app can start in.</summary>
    public const string SpaceNotReady = "space_not_ready";

    /// <summary>The chosen server cannot run an app now.</summary>
    public const string ServerNotUsable = "server_not_usable";

    /// <summary>A new version named another server than the app's.</summary>
    public const string ServerFixed = "server_fixed";

    /// <summary>The package is an app already.</summary>
    public const string AppExists = "app_exists";

    /// <summary>The app's package is not its alone.</summary>
    public const string PackageShared = "package_shared";
}
