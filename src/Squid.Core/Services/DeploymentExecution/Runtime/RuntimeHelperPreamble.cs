using Squid.Core.Services.DeploymentExecution.Intents;
using Squid.Core.Services.DeploymentExecution.Runtime.Bundles;
using Squid.Message.Models.Deployments.Execution;

namespace Squid.Core.Services.DeploymentExecution.Runtime;

/// <summary>
/// The runtime helper functions alone (<c>set_squidvariable</c>, <c>new_squidartifact</c>, <c>fail_step</c>, <c>write_squidwarning</c> and their PowerShell
/// twins), placed in front of a Run Script step's own script. For transports whose wrapper already runs before the user script (the Kubernetes context and
/// namespace preambles), so defining functions first cannot displace a shebang, a <c>param()</c> block or a <c>using</c> statement the user relies on.
/// Unlike the SSH bundle it exports no deployment variables: those reach a Kubernetes script through <c>#{...}</c> substitution, and exporting them would let a
/// variable named PATH or KUBECONFIG overwrite the real one.
/// </summary>
public static class RuntimeHelperPreamble
{
    private const string EndMarker = "# --- end squid runtime helpers ---";

    /// <summary>The script a Run Script step runs: with the helpers when the intent asks for them (<see cref="RunScriptIntent.InjectRuntimeBundle"/>).</summary>
    public static string For(RunScriptIntent intent) => intent.InjectRuntimeBundle ? Prepend(intent.ScriptBody, intent.Syntax) : intent.ScriptBody;

    /// <summary>The helpers for <paramref name="syntax"/> followed by <paramref name="scriptBody"/>; a syntax without helpers (Python) is returned unchanged.</summary>
    public static string Prepend(string scriptBody, ScriptSyntax syntax) => syntax switch
    {
        ScriptSyntax.Bash => Join(BashRuntimeBundle.Helpers, scriptBody),
        ScriptSyntax.PowerShell => Join(PowerShellRuntimeBundle.Helpers, scriptBody),
        _ => scriptBody
    };

    private static string Join(string helpers, string scriptBody) => $"{helpers.TrimEnd()}\n{EndMarker}\n{scriptBody}";
}
