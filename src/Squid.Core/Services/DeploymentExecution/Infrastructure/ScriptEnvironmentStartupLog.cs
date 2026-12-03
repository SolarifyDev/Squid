using Squid.Core.Settings.Scripts;

namespace Squid.Core.Services.DeploymentExecution.Infrastructure;

/// <summary>Says once, at startup, which inherited variables server-local scripts do not get (names only), so an operator who needs one knows which setting extends the allow list.</summary>
public sealed class ScriptEnvironmentStartupLog(ScriptEnvironmentSetting setting = null) : IStartable
{
    public void Start() => Report(ScriptEnvironmentPolicy.CurrentProcessEnvironment().ToList());

    /// <summary>The names dropped (and logged); empty when none was.</summary>
    internal List<string> Report(List<KeyValuePair<string, string>> inherited)
    {
        var dropped = new ScriptEnvironmentPolicy(setting).DroppedNames(inherited);

        if (dropped.Count == 0) return dropped;

        Log.Information("Scripts that run on the server do not inherit {Count} of the server's environment variables, which are Squid's own secrets or were hidden in {HideSetting}: {Names}. Every other variable is passed on",
            dropped.Count, $"{ScriptEnvironmentSetting.SectionName}:{nameof(ScriptEnvironmentSetting.AdditionalDeniedNames)}", string.Join(", ", dropped));

        return dropped;
    }
}
