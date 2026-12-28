namespace Squid.Core.Services.Publishing.OwnSteps;

/// <summary>What is the same in every step publishing makes, whatever the recipe. A changed value here makes the steps of every app look changed by hand.</summary>
internal static class MadeStep
{
    public const string Type = "Action";
    public const string Condition = "Success";
    public const string StartTrigger = "StartAfterPrevious";
    public const string PackageRequirement = "LetSquidDecide";
}
