namespace Squid.Message.Models.Publishing;

/// <summary>What decides the Dockerfile of a .NET project. Only values of fixed lists, so nothing a project says can become part of it.</summary>
public sealed record DotNetBuildChoices
{
    /// <summary>What the app is built for and runs with.</summary>
    public DotNetRelease Target { get; init; } = DotNetRelease.DotNet10;

    /// <summary>The tools it is built with: as new as the newest project beside it asks for.</summary>
    public DotNetRelease Sdk { get; init; } = DotNetRelease.DotNet10;
}

/// <summary>The number is the major version.</summary>
public enum DotNetRelease
{
    DotNet8 = 8,
    DotNet9 = 9,
    DotNet10 = 10,
    DotNet11 = 11
}
