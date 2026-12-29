using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Exceptions;

/// <summary>Publishing would replace steps that are not as it made them, and nobody who may has decided that yet. Nothing was changed.</summary>
public sealed class StepsChangedByHandException(ChangedSteps steps) : InvalidOperationException($"{What(steps)} {Ask(steps.Question)}{Where(steps.VersionWithThem)}")
{
    public const string ErrorKind = "steps_changed_by_hand";

    /// <summary>The fields of the request the answer goes into; the names of the steps and what they are now are given under them.</summary>
    public const string Field = "steps";
    public const string Sha256Field = "stepsSha256";

    private const string Replace = "let Squid make them again (steps: replace), which loses what was changed in them";

    public ChangedSteps Steps { get; } = steps;

    public string Names => string.Join(", ", Steps.Names);

    private static string What(ChangedSteps steps) => steps.Names.Count switch
    {
        0 => "The steps Squid made for this app are gone.",
        1 => $"The step Squid made for this app is not as it made it: {steps.Names[0]}.",
        _ => $"The steps Squid made for this app are not as it made them: {string.Join(", ", steps.Names)}."
    };

    private static string Ask(StepsQuestion question) => question switch
    {
        StepsQuestion.OtherRecipe => $"This version needs steps of another kind, so they cannot be kept: {Replace}, or publish this version as an app of its own.",
        StepsQuestion.NoPackage => $"None of them deploys the app's package any more, so with them this version would not be published: {Replace}, or add the package to one of them in Deploy.",
        StepsQuestion.ChangedSince => "They changed after somebody agreed that they may be replaced. Look at them again and decide anew.",
        StepsQuestion.NeedsAPerson => "Only a person can agree that Squid replaces them: signed in to Squid, or by approving the plan that says so. An API key or an AI agent cannot. Keeping them (steps: keep) is open to everybody who may publish.",
        _ => $"This version needs new ones. Keep them as they are (steps: keep), or {Replace}."
    };

    private static string Where(string version) => version == null ? string.Empty : $" Version {version} was published with them as they are now, so its release still shows them.";
}
