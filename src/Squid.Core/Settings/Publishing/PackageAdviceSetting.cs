namespace Squid.Core.Settings.Publishing;

/// <summary>What asking a model about a package may cost. Code defaults only.</summary>
public class PackageAdviceSetting : IConfigurationSetting
{
    /// <summary>How long one question may take, reading the package included.</summary>
    public TimeSpan MaxTime { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>How often one question calls the model. Every call sends the whole conversation again.</summary>
    public int MaxTurns { get; set; } = 6;

    /// <summary>The most a model may write in one turn; less where the assistant's own setting says less.</summary>
    public int MaxOutputTokens { get; set; } = 16_000;

    /// <summary>What is sent with the question: names, facts and files.</summary>
    public int MaxBytesAtStart { get; set; } = 128 * 1024;

    public int MaxFilesAtStart { get; set; } = 12;

    /// <summary>All that is sent of a package, with what the model asks for. Never more than half of what the model can hold.</summary>
    public int MaxBytes { get; set; } = 256 * 1024;

    /// <summary>How many files a model may ask for, the ones it does not get included.</summary>
    public int MaxFilesAskedFor { get; set; } = 20;

    /// <summary>What is sent of the output of a publish that failed: the end of it, cut after it was cleaned.</summary>
    public int MaxOutputLines { get; set; } = 100;

    public int MaxOutputBytes { get; set; } = 8 * 1024;

    /// <summary>What is read and cleaned for it: more than is sent, so a secret of many lines is known by its beginning.</summary>
    public int MaxOutputLinesRead { get; set; } = 1000;

    public int MaxOutputCharactersRead { get; set; } = 256 * 1024;

    /// <summary>How much of what was found in the project before goes with it.</summary>
    public int MaxFactLines { get; set; } = 100;

    public int MaxProposals { get; set; } = 20;

    /// <summary>How many questions one person may ask in a space within an hour, failed ones included.</summary>
    public int MaxPerPersonAndHour { get; set; } = 5;

    public int MaxPerSpaceAndHour { get; set; } = 30;

    /// <summary>How many questions of a space may be open at once.</summary>
    public int MaxOpenPerSpace { get; set; } = 2;

    /// <summary>The same for all spaces together, on all servers: they share the workers with the deployments.</summary>
    public int MaxOpen { get; set; } = 10;

    /// <summary>How long a server holds a question without renewing it. After that another one takes over, and asks from the beginning.</summary>
    public TimeSpan Lease { get; set; } = TimeSpan.FromSeconds(60);

    public TimeSpan RenewEvery { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>How often a question may be left by a server that stopped or failed on it before it ends. Each time may cost as much as the first.</summary>
    public int MaxFailures { get; set; } = 3;

    /// <summary>How often an answer is stored that the database could not take just then. It was paid for, so the model is not asked again.</summary>
    public int MaxTimesStored { get; set; } = 3;

    public TimeSpan StoreAgainAfter { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>How long a failed question is kept. An answered one goes with its version.</summary>
    public TimeSpan KeepFailed { get; set; } = TimeSpan.FromDays(7);
}
