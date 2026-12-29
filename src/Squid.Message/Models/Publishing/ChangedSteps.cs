namespace Squid.Message.Models.Publishing;

/// <summary>What may happen to the steps of an app that a person changed, when a new version would replace them.</summary>
public static class PublishStepsAnswers
{
    /// <summary>They stay, for this version and the later ones. Squid no longer makes the steps of the app, until somebody answers with <see cref="Replace"/>.</summary>
    public const string Keep = "keep";

    /// <summary>Squid makes them again and the changes are lost. Only a person may decide that.</summary>
    public const string Replace = "replace";

    public static IReadOnlyList<string> DecisionsOf(string answer) => answer == Replace ? ["Let Squid make the steps of the app again: what a person changed in them is lost"] : [];
}

/// <summary>Steps of an app that are not as Squid made them, for whoever decides what happens to them.</summary>
public sealed record ChangedSteps
{
    /// <summary>All the steps Squid made. Which of them was changed cannot be told.</summary>
    public IReadOnlyList<string> Names { get; init; } = [];

    /// <summary>What they are now, to be sent back with the answer <see cref="PublishStepsAnswers.Replace"/>.</summary>
    public string Sha256 { get; init; }

    /// <summary>The newest version, when it was published with the steps as they are now: they can still be read in its release. Null otherwise.</summary>
    public string VersionWithThem { get; init; }

    public StepsQuestion Question { get; init; }
}

public enum StepsQuestion
{
    /// <summary>Keep them or replace them.</summary>
    KeepOrReplace = 1,

    /// <summary>The version needs steps of another kind, so these would deploy it wrongly.</summary>
    OtherRecipe = 2,

    /// <summary>None of them deploys the package any more, so with them the version would not be published.</summary>
    NoPackage = 3,

    /// <summary>They changed after somebody agreed that they may be replaced.</summary>
    ChangedSince = 4,

    /// <summary>Somebody who is not a person signed in agreed that they may be replaced.</summary>
    NeedsAPerson = 5
}
