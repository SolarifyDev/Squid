namespace Squid.Core.Settings.Publishing;

/// <summary>How the databases Squid made for apps are looked after. Code defaults only.</summary>
public class AppDatabaseSetting : IConfigurationSetting
{
    /// <summary>The good backups that stay on the server.</summary>
    public int BackupsKept { get; set; } = 7;

    /// <summary>The hour (UTC) from which the backup of the day is due.</summary>
    public int BackupHour { get; set; } = 18;

    /// <summary>After one that did not work.</summary>
    public TimeSpan BackupAgainAfter { get; set; } = TimeSpan.FromHours(3);

    /// <summary>How many of all servers together are worked on at once: they share the workers with the deployments.</summary>
    public int MaxAtOnce { get; set; } = 5;

    /// <summary>What stays free on the disk; a tenth of it where that is more.</summary>
    public int SpareMegabytes { get; set; } = 2048;

    /// <summary>How long the server may take. A deployment to it waits as long.</summary>
    public TimeSpan Patience { get; set; } = TimeSpan.FromHours(1);

    /// <summary>After this, one that never ended counts as interrupted and another may start.</summary>
    public TimeSpan LostAfter { get; set; } = TimeSpan.FromMinutes(75);

    /// <summary>An app that ran this long without starting again after a restore is well.</summary>
    public TimeSpan Steady { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long it has for that before the data from before is given back.</summary>
    public TimeSpan WaitForApp { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>How long the history of a backup that is gone is kept.</summary>
    public TimeSpan KeepHistory { get; set; } = TimeSpan.FromDays(90);
}
