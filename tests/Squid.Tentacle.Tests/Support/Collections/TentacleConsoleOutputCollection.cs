namespace Squid.Tentacle.Tests.Support.Collections;

/// <summary>
/// For tests that read what the code under test prints: <c>Console.SetOut</c> replaces the output of the whole process, so whatever a test class
/// running beside them prints would land in their text.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class TentacleConsoleOutputCollection
{
    public const string Name = "Tentacle.ConsoleOutput";
}
