namespace Squid.Message.Models.Publishing;

/// <summary>What a publish says about the database of an app, when it says something.</summary>
public static class DatabaseAnswer
{
    /// <summary>One is made on somebody's server, or the app no longer gets the one it has: a person decides either, also for a new app.</summary>
    public static IReadOnlyList<string> DecisionsOf(string kind) => kind switch
    {
        null => [],
        _ when string.IsNullOrWhiteSpace(kind) => ["Stop giving the app its database: the data stays on the server, and the app no longer reaches it"],
        _ => [$"Make a {kind.Trim()} database for the app on its server, unless it has one already"]
    };
}
