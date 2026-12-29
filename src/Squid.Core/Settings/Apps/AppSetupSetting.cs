namespace Squid.Core.Settings.Apps;

/// <summary>Tunables of the runs that publish apps. Code defaults only.</summary>
public class AppSetupSetting : IConfigurationSetting
{
    /// <summary>How long a server holds a run without renewing it. After that another one takes over.</summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>How often the holder renews. A holder that could not renew for three quarters of the lease stops by itself, before anybody else can take over.</summary>
    public TimeSpan RenewEvery { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>How long after it was started a run may still begin to publish. Later it ends instead: nobody expects it any more.</summary>
    public TimeSpan PublishWithin { get; set; } = TimeSpan.FromDays(1);

    /// <summary>How often a run may publish: the first time, and again after Squid repaired something.</summary>
    public int MaxPublishes { get; set; } = 5;

    /// <summary>How long after it was started a run may still publish again.</summary>
    public TimeSpan ApprovedFor { get; set; } = TimeSpan.FromHours(1);

    /// <summary>How often in a row a run may be left by a server that stopped or failed on it before it ends.</summary>
    public int MaxFailures { get; set; } = 3;

    /// <summary>How many runs that are not over one person may have in a space.</summary>
    public int MaxOpenPerPerson { get; set; } = 10;

    /// <summary>How many runs that are not over a space may have.</summary>
    public int MaxOpenPerSpace { get; set; } = 100;

    /// <summary>How many of them one person may have that still read a repository, which takes the server's network, disk and time.</summary>
    public int MaxFetchingPerPerson { get; set; } = 2;

    /// <summary>The same for a space.</summary>
    public int MaxFetchingPerSpace { get; set; } = 10;

    /// <summary>The same for all spaces together: they share the workers of the servers with the deployments.</summary>
    public int MaxFetching { get; set; } = 10;

    /// <summary>How long a request may ask a repository which commit it is at. A call that applies a plan does that and then reads the repository, and many callers and proxies give up after 60 seconds: the two together leave room for the rest.</summary>
    public TimeSpan CheckSourceWithin { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a request may read a repository. A larger one is published by a run, which has more time.</summary>
    public TimeSpan ReadSourceWithin { get; set; } = TimeSpan.FromSeconds(35);

    /// <summary>How long the access token of a publish that made no app is kept, so that the same person need not enter it again when they try once more.</summary>
    public TimeSpan KeepUnusedSource { get; set; } = TimeSpan.FromDays(1);

    /// <summary>How long a run is kept after it ended, in a space that did not choose.</summary>
    public TimeSpan KeepFinished { get; set; } = TimeSpan.FromDays(30);

    /// <summary>How many old runs one statement deletes.</summary>
    public int CleanUpBatch { get; set; } = 500;
}
