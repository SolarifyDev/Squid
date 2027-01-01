using Squid.Message.Models.Publishing;

namespace Squid.Core.Services.Publishing.Recipes.Build;

/// <summary>How Squid would build a project, whatever it is written in. With a <see cref="Problem"/> it cannot, and the rest is empty.</summary>
public sealed record BuildDraft
{
    /// <summary>One sentence for the person: why not, and what to do instead.</summary>
    public string Problem { get; init; }

    /// <summary>One of <see cref="BuildDescriptionKinds"/>.</summary>
    public string Kind { get; init; }

    /// <summary>The whole text. No word of the project may be in it: only what the kind chose from its own lists.</summary>
    public string Dockerfile { get; init; }

    /// <summary>The file that has to be in the folder that is built, from a fixed list. Null when the build itself looks for it.</summary>
    public string ProjectFile { get; init; }

    /// <summary>What of the project never reaches the build, beside what is left out for every kind: lines of a <c>.dockerignore</c>.</summary>
    public IReadOnlyList<string> LeftOut { get; init; } = [];

    /// <summary>Addresses of packages in the project's files are searched for a login, and one stops the build before it starts. For files that cannot be left out, because the build needs them.</summary>
    public bool RefusesLoginsOfPackages { get; init; }

    /// <summary>The port a person gives, which the app is told in <c>PORT</c>. False for files behind a web server of Squid's, which always has the same one.</summary>
    public bool TakesPort { get; init; }

    /// <summary>The Node version it is built with when the project asks for another one: a build that fails says so. Null otherwise.</summary>
    public int? NodeToTell { get; init; }

    /// <summary>What was chosen, for the person to read.</summary>
    public IReadOnlyList<BuildChoice> Shown { get; init; } = [];
}
