namespace Squid.Message.Models.Publishing;

/// <summary>What the release of a version can be without, so that publishing that version again would leave out what is asked for.</summary>
public static class ReleaseSettings
{
    /// <summary>It was made when the app had no variables.</summary>
    public const string Variables = "variables";

    /// <summary>It was made with the parts the app had then.</summary>
    public const string Parts = "parts";

    /// <summary>It was made when the app kept no folder, so it would start without the kept files.</summary>
    public const string Files = "files";

    /// <summary>It was made when the app had no database, so it would start without it.</summary>
    public const string Database = "database";

    /// <summary>It was made with other steps than the ones to be kept, or with the ones to be replaced.</summary>
    public const string Steps = "steps";
}
