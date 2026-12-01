namespace Squid.Core.Settings.BuiltInFeed;

/// <summary>Tunables of the built-in package feed. Code defaults; an optional <c>BuiltInFeed</c> section overrides them.</summary>
public class BuiltInFeedSetting : IConfigurationSetting
{
    public const int DefaultEphemeralUnusedGraceHours = 24;

    public BuiltInFeedSetting() { }

    public BuiltInFeedSetting(IConfiguration configuration)
    {
        configuration.GetSection("BuiltInFeed").Bind(this);
    }

    /// <summary>
    /// How long an ephemeral upload that no running deployment uses is kept before the daily backstop removes its file: it covers a push that was never deployed and
    /// a deployment that ended without the pipeline (a queued task cancelled, the reaper ending a task). Ephemeral files of deployments that end normally go at once.
    /// Non-positive values fall back to the default.
    /// </summary>
    public int EphemeralUnusedGraceHours { get; set; } = DefaultEphemeralUnusedGraceHours;

    public TimeSpan EphemeralUnusedGrace => TimeSpan.FromHours(EphemeralUnusedGraceHours > 0 ? EphemeralUnusedGraceHours : DefaultEphemeralUnusedGraceHours);
}
