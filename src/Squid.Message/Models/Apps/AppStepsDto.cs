namespace Squid.Message.Models.Apps;

/// <summary>The steps Squid made for an app, and whether they are still its own.</summary>
public class AppStepsDto
{
    /// <summary>In the order they run. Empty when somebody deleted them.</summary>
    public IReadOnlyList<string> Names { get; set; } = [];

    /// <summary>They are not as Squid made them: somebody changed one, or it cannot be told that nobody did.</summary>
    public bool Changed { get; set; }

    /// <summary>A person said that they stay as they changed them, so Squid no longer makes the steps of this app.</summary>
    public bool Kept { get; set; }

    /// <summary>What they are now: sent as <c>stepsSha256</c> with the answer that they may be replaced. Null when they are as Squid made them.</summary>
    public string Sha256 { get; set; }

    /// <summary>The newest version, when it was published with the steps as they are now, so that its release still shows them; null otherwise.</summary>
    public string VersionWithThem { get; set; }
}
