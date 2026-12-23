namespace Squid.IntegrationTests.Services.Authorization.Independent;

public enum Kind { Project, ProjectGroup, Environment, Machine, Channel, VariableSet, Process, Release, Deployment, Task }

/// <summary>Something in a space. What it is part of is written out in full: its project and that project's group, and every environment it sits in.</summary>
public sealed record Thing(Kind Kind, int Id, int Space, int? Project = null, int? Group = null, params int[] Environments);

/// <summary>A role given to a team the person is in: everywhere when it names no space, and limited only by the lists that are not empty.</summary>
public sealed record Grant(int Id, IReadOnlyList<string> Permissions, int? Space, int[] Projects, int[] Groups, int[] Environments);

public sealed record Person(int Id, string Name, IReadOnlyList<Grant> Grants);

public sealed record World(int Space, IReadOnlyList<Thing> Things, IReadOnlyList<Person> People);
