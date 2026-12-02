namespace Squid.Message.Enums;

/// <summary>The change-risk tier of a command.</summary>
public enum ChangeRisk
{
    /// <summary>Creates or edits that are easy to undo and affect nothing running (a new project, a renamed group).</summary>
    Low = 1,

    /// <summary>Changes how future deployments behave or shared configuration (processes, variables, lifecycles, releases, feeds, policies).</summary>
    Medium = 2,

    /// <summary>Runs or stops something, deletes, or touches identity, security or credentials (deployments, tasks, users, teams, keys, accounts).</summary>
    High = 3
}
