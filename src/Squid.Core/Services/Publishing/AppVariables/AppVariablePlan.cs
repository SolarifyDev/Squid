using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.AppVariables;

/// <summary>What a publish does to the variables of the app.</summary>
public sealed class AppVariablePlan
{
    public List<PlannedAppVariable> Variables { get; init; } = [];

    /// <summary>Stored for parts the app gets back or no longer has, and not named by the request. Nothing changes them.</summary>
    public List<PublishPreviewStoredVariableDto> StoredForParts { get; init; } = [];

    /// <summary>Whether the app has a variable in any environment once this is done. They share one process, so it passes variables on for all of them or for none.</summary>
    public bool HasAny { get; init; }

    /// <summary>Whether it has one in the environment published to.</summary>
    public bool HasAnyInEnvironment { get; init; }

    /// <summary>Under which prefixes those are stored: what the app's steps have to pass on for the app to get them all.</summary>
    public IReadOnlyList<string> PrefixesInEnvironment { get; init; } = [];

    /// <summary>What the app itself finds set there once this is done, without the ones for single parts.</summary>
    public IReadOnlyCollection<string> NamesInEnvironment { get; init; } = [];

    public bool ChangesAnything => Variables.Any(v => v.Change != AppVariableChange.Keep);
}

public sealed record PlannedAppVariable(string Name, AppVariableChange Change, bool IsSensitive, string Value)
{
    /// <summary>The part of the app it is for, or null for the whole app.</summary>
    public string Part { get; init; }

    /// <summary>Somebody made one by this name that also applies here, for more than this environment. It is left as it is.</summary>
    public bool AlsoOnVariablesPage { get; init; }
}
