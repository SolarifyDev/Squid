using System.Globalization;

namespace Squid.Core.Services.LiveEvents;

/// <summary>One piece of long work that can be followed live: what kind of work it is, and which one.</summary>
public readonly record struct LiveTopic(string Kind, string Id)
{
    public const string ServerTaskKind = "server-task";

    public static LiveTopic ServerTask(int taskId) => new(ServerTaskKind, taskId.ToString(CultureInfo.InvariantCulture));
}
