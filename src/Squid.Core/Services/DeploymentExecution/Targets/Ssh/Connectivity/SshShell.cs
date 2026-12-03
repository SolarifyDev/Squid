namespace Squid.Core.Services.DeploymentExecution.Ssh;

/// <summary>
/// The one place a value becomes a word of a remote shell command. Every command the SSH transport builds from a path or other
/// value goes through <see cref="Quote"/>, so a space, quote, <c>$</c>, backtick or <c>;</c> in a configured directory stays literal.
/// </summary>
public static class SshShell
{
    public static string Quote(string value)
    {
        value ??= string.Empty;

        if (value.Contains('\0'))
            throw new ArgumentException("A remote shell word cannot contain a null character", nameof(value));

        return "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
    }
}
