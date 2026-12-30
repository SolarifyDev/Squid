namespace Squid.Message.Models.Publishing;

/// <summary>A Dockerfile an app was given instead of one of its project, as it was read and checked.</summary>
public sealed class AppDockerfile
{
    /// <summary>The text as it is kept and built: every line ends in <c>\n</c>.</summary>
    public string Text { get; init; }

    /// <summary>Of <see cref="Text"/>, in small letters.</summary>
    public string Sha256 { get; init; }

    /// <summary>The TCP ports the image it makes announces, in the order they are written.</summary>
    public IReadOnlyList<int> Ports { get; init; } = [];

    /// <summary>It says nowhere how the app starts, so the image it starts from has to.</summary>
    public bool StartsAsItsImageDoes { get; init; }

    /// <summary>Why it is not taken; empty when it is.</summary>
    public IReadOnlyList<AppDockerfileProblem> Problems { get; init; } = [];
}

/// <summary>One thing that keeps a Dockerfile from being taken. Neither text repeats anything of the Dockerfile, as that may be a secret.</summary>
/// <param name="Line">Where the instruction begins, from 1; null for the whole text.</param>
public sealed record AppDockerfileProblem(int? Line, string Problem, string Instead);
