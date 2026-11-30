namespace Squid.Message.Models.Connectivity;

/// <summary>
/// The outcome of a "Test connection": whether it worked, why not in plain language, and what the check printed.
/// Never contains a secret.
/// </summary>
public sealed record ConnectionTestResult
{
    public bool Successful { get; init; }

    /// <summary>One plain-language sentence: what was proven, or the most likely reason it failed and what to change.</summary>
    public string Cause { get; init; }

    /// <summary>What the check printed or the service answered, for the details.</summary>
    public string Output { get; init; }

    /// <summary>Who the credentials turned out to be, when the service says (for example the AWS ARN or the service account email).</summary>
    public string Identity { get; init; }

    /// <summary>False when the credential cannot be proven on its own (a token, a password); see <see cref="Cause"/>.</summary>
    public bool Verifiable { get; init; } = true;

    public DateTimeOffset CheckedAt { get; init; }
}

/// <summary>One target's result when an account is tested through the targets that use it.</summary>
public sealed record TargetConnectionTestResult
{
    public int MachineId { get; init; }

    public string MachineName { get; init; }

    public ConnectionTestResult Result { get; init; }
}
