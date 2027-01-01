using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes.Build;

/// <summary>The language an app is built with and its version, as one text such as <c>node 24</c>. It is kept with the project, so the form never changes.</summary>
public static class BuildRuntime
{
    private static readonly string[] Languages = [BuildChoiceNames.Node, BuildChoiceNames.Python, BuildChoiceNames.DotNet];

    /// <summary>Null when Squid does not write how the app is built.</summary>
    public static string Of(BuildDescription build) => build?.Choices.Find(c => Languages.Contains(c.Name)) is { } choice ? $"{choice.Name} {choice.Value}" : null;

    /// <summary>The version in a kept text; null when it is of another language, or none.</summary>
    public static string VersionOf(string runtime, string language) => runtime?.Split(' ') is [var name, var version] && name == language ? version : null;
}
