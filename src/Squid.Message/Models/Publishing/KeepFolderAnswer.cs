namespace Squid.Message.Models.Publishing;

/// <summary>What a publish says about the folder an app keeps, when it says something.</summary>
public static class KeepFolderAnswer
{
    /// <summary>Starting to keep one takes nothing away. An app that exists may keep one already, and giving that up or taking another leaves its files behind: a person decides that.</summary>
    public static IReadOnlyList<string> DecisionsOf(string folder, bool isNewApp) => folder switch
    {
        null => [],
        _ when isNewApp => [],
        _ when string.IsNullOrWhiteSpace(folder) => ["Stop keeping the folder of the app: the files kept until now stay on the server, and the app no longer has them"],
        _ => [$"Keep the folder {folder.Trim()} of the app. If it keeps another one until now, the files in that one stay on the server, and the app no longer has them"]
    };
}
