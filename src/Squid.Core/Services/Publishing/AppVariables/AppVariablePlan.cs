using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.AppVariables;

/// <summary>What a publish does to the variables of the app.</summary>
public sealed class AppVariablePlan
{
    public List<PlannedAppVariable> Variables { get; init; } = [];

    /// <summary>Whether the app has a variable in any environment once this is done. They share one process, so it passes variables on for all of them or for none.</summary>
    public bool HasAny { get; init; }

    /// <summary>Whether it has one in the environment published to.</summary>
    public bool HasAnyInEnvironment { get; init; }

    public bool ChangesAnything => Variables.Any(v => v.Change != AppVariableChange.Keep);
}

public sealed record PlannedAppVariable(string Name, AppVariableChange Change, bool IsSensitive, string Value)
{
    /// <summary>Somebody made one by this name that also applies here, for more than this environment. It is left as it is.</summary>
    public bool AlsoOnVariablesPage { get; init; }
}
