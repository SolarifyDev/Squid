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

    public int MaxProposals { get; set; } = 20;
}
