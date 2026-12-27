using System.Text;
using System.Text.RegularExpressions;

namespace Squid.Core.Services.Publishing.Recipes;

/// <summary>
/// Which variables the script can hand to <c>docker run</c>. A value on one line may have any name. One of several lines, or a very long one, travels in the environment of the docker
/// command itself, so its name must be one a shell can export and must mean nothing to docker or bash. Used when a variable is stored and, through the script's own check, when it is passed on.
/// </summary>
public static class DockerVariableRules
{
    public const string ShellNameReason = "a name of letters, digits and underscores";

    public const string HarmlessNameReason = "a name that means nothing to the docker command itself";

    // The script counts characters, which can never be more than the bytes counted here: what passes here passes there.
    private const int MaxLineBytes = 16_000;

    private static readonly Regex ShellName = new(@"^[A-Za-z_][A-Za-z0-9_]*\z", RegexOptions.CultureInvariant);

    /// <summary>In capitals, a <c>*</c> standing for anything: where docker finds its programs, libraries, settings and certificates, the Docker it talks to, and what bash reserves.</summary>
    private static readonly string[] Reserved =
    [
        "PATH", "HOME", "USER", "LOGNAME", "SHELL", "PWD", "OLDPWD", "TMPDIR", "ENV", "IFS", "PS4", "CDPATH", "GLOBIGNORE", "POSIXLY_CORRECT", "UID", "EUID", "PPID", "SHLVL", "SHELLOPTS", "FUNCNAME", "DIRSTACK", "GROUPS", "RANDOM", "SECONDS", "LINENO", "_",
        "DOCKER_*", "BUILDKIT_*", "BUILDX_*", "LD_*", "DYLD_*", "BASH*", "LC_*", "LANG", "LANGUAGE", "XDG_*", "SSL_CERT_*", "SSH_AUTH_SOCK", "SSH_ASKPASS", "SSH_AGENT_PID", "GODEBUG", "GOTRACEBACK", "GOMAXPROCS", "GOMEMLIMIT", "GOGC", "GOROOT", "GOCOVERDIR", "*_PROXY", "SQUID_RUN_*"
    ];

    private static readonly Regex ReservedName = new($"^(?:{string.Join('|', Reserved.Select(name => Regex.Escape(name).Replace(@"\*", ".*")))})\\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>The reserved names as the pattern of a <c>case</c> in the script.</summary>
    public static string ReservedCasePattern => string.Join('|', Reserved);

    /// <summary>Why the script would refuse this variable, or null when it can pass it on.</summary>
    public static string WhyNot(string name, string value)
    {
        if (FitsALine(value)) return null;

        if (!ShellName.IsMatch(name)) return $"The variable '{name}' has a value of several lines or a very long one, which only works with {ShellNameReason}. Rename it.";

        return ReservedName.IsMatch(name) ? $"The variable '{name}' has a value of several lines or a very long one, which only works with {HarmlessNameReason}. Rename it, or put its value on one line." : null;
    }

    private static bool FitsALine(string value) => value.IndexOfAny(['\n', '\r']) < 0 && Encoding.UTF8.GetByteCount(value) <= MaxLineBytes;
}
