using Squid.Core.Extensions;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Core.Services.DeploymentExecution.Intents;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Core.Services.DeploymentExecution.Script.Files;
using Squid.Core.Services.DeploymentExecution.Validation;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Execution;
using Squid.Message.Models.Deployments.Process;

namespace Squid.Core.Services.DeploymentExecution.Handlers;

public class RunScriptActionHandler(
    IGitScriptSourceReader gitScriptSourceReader,
    IPackageScriptSourceReader packageScriptSourceReader = null) : IActionHandler
{
    private readonly IPackageScriptSourceReader _packageScriptSourceReader = packageScriptSourceReader ?? new PackageScriptSourceReader();

    public string ActionType => SpecialVariables.ActionTypes.Script;

    /// <summary>
    /// Plan-time static requirements: RunScript is OS-agnostic — it works on
    /// any OS that has a usable shell. The transport-level
    /// <c>ITransportCapabilities.SupportedSyntaxes</c> + the existing
    /// <c>CapabilityValidator.ValidateScriptSyntax</c> handle whether the
    /// specific syntax (bash / powershell / python) is supported. So all we
    /// need to declare here is "any of windows / linux / macos is fine" —
    /// which is a no-op match against any concrete-OS target, but EXCLUDES a
    /// target whose OS is explicitly something unsupported.
    ///
    /// <para>Equivalent to declaring zero requirements (since the OR set
    /// covers every projected OS value) but kept explicit so future operators
    /// adding a new OS taxonomy entry remember to extend this list.</para>
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlySet<string>> StaticRequirements { get; } =
        CapabilityRequirements.Empty
            .Require(CapabilityKeys.OsSlot,
                CapabilityKeys.Os.Windows,
                CapabilityKeys.Os.Linux,
                CapabilityKeys.Os.MacOS);

    /// <summary>
    /// Produces a <see cref="RunScriptIntent"/> whose body is the action's inline script, or the text read from its Git
    /// repository / acquired package. <c>InjectRuntimeBundle = true</c> so the runtime helpers
    /// (<c>set_squidvariable</c>, <c>new_squidartifact</c>, <c>fail_step</c>) are injected by the SSH and Kubernetes
    /// renderers. Tentacle and server-local scripts run the user's script as written (it comes first, so a shebang or a
    /// <c>param()</c> block keeps working).
    ///
    /// <para><b>P0-1 fix</b> — validates that <see cref="SpecialVariables.Action.ScriptBody"/>
    /// is non-blank when the source is inline. The pre-fix behaviour silently emitted an empty intent and let the shell
    /// execute a no-op script (<c>set -e</c> immediate exit), reporting success. That hid
    /// misconfigured steps where an operator forgot to fill in the script — the deploy was
    /// "✅ green" while doing nothing, and downstream steps that read output variables saw
    /// stale / missing values and produced subtle bugs in production.</para>
    ///
    /// <para>The planner stub at <c>DeploymentPlanner.BuildStubIntent</c> intentionally uses
    /// an empty body and is NOT routed through this method — it only goes through capability
    /// validation, never execution.</para>
    /// </summary>
    async Task<ExecutionIntent> IActionHandler.DescribeIntentAsync(ActionExecutionContext ctx, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(ctx);

        var actionName = ctx.Action?.Name ?? "(unknown)";
        var stepName = ctx.Step?.Name ?? "(unknown)";
        var source = ResolveSource(ctx, actionName, stepName);

        var gitScript = source == SpecialVariables.ScriptSources.GitRepository
            ? await ReadGitScriptAsync(ctx, actionName, stepName, ct).ConfigureAwait(false) : null;
        var scriptBody = source switch
        {
            SpecialVariables.ScriptSources.GitRepository => gitScript.Body,
            SpecialVariables.ScriptSources.Package => ReadPackageScript(ctx, actionName, stepName),
            _ => ReadInlineScript(ctx, actionName, stepName)
        };

        if (string.IsNullOrWhiteSpace(scriptBody))
        {
            var scriptPath = ctx.Action.GetProperty(source == SpecialVariables.ScriptSources.GitRepository
                ? SpecialVariables.Action.ScriptPath : SpecialVariables.Action.ScriptFileName);
            throw new DeploymentValidationException(
                $"RunScript action '{actionName}' in step '{stepName}' has an empty or whitespace-only script file '{scriptPath}'.");
        }

        var intent = new RunScriptIntent
        {
            Name = "run-script",
            StepName = ctx.Step?.Name ?? string.Empty,
            ActionName = ctx.Action?.Name ?? string.Empty,
            ScriptBody = scriptBody,
            GitCommit = gitScript?.Commit,
            Syntax = ResolveSyntax(ctx.Action, source),
            InjectRuntimeBundle = true,
            Assets = VariablesFileOf(ctx)
        };

        return intent;
    }

    private static string ResolveSource(ActionExecutionContext ctx, string actionName, string stepName)
    {
        var value = ctx.Action.GetProperty(SpecialVariables.Action.ScriptSource);
        var source = RunScriptSourceConfiguration.GetConfiguredSource(ctx.Action);

        if (source != null) return source;

        // Older versions always ran a saved inline body, even when imported source metadata was unfamiliar.
        if (string.IsNullOrWhiteSpace(value) || !string.IsNullOrWhiteSpace(ctx.Action.GetProperty(SpecialVariables.Action.ScriptBody)))
            return SpecialVariables.ScriptSources.Inline;

        throw new DeploymentValidationException(
            $"RunScript action '{actionName}' in step '{stepName}' has an unknown ScriptSource '{value}'. " +
            $"Use one of {SpecialVariables.ScriptSources.Inline}, {SpecialVariables.ScriptSources.GitRepository} or {SpecialVariables.ScriptSources.Package}.");
    }

    internal static string NormalizeSource(string value)
    {
        value = value?.Trim();

        if (string.Equals(value, SpecialVariables.ScriptSources.GitRepository, StringComparison.OrdinalIgnoreCase))
            return SpecialVariables.ScriptSources.GitRepository;

        if (string.Equals(value, SpecialVariables.ScriptSources.Package, StringComparison.OrdinalIgnoreCase))
            return SpecialVariables.ScriptSources.Package;

        return string.Equals(value, SpecialVariables.ScriptSources.Inline, StringComparison.OrdinalIgnoreCase)
            ? SpecialVariables.ScriptSources.Inline : null;
    }

    private static string ReadInlineScript(ActionExecutionContext ctx, string actionName, string stepName)
    {
        var scriptBody = ctx.Action?.GetProperty(SpecialVariables.Action.ScriptBody);

        if (string.IsNullOrWhiteSpace(scriptBody))
            throw new DeploymentValidationException(
                $"RunScript action '{actionName}' in step '{stepName}' has an empty or whitespace-only ScriptBody. " +
                $"This usually means the step's script field was left blank during configuration. " +
                $"Set the '{SpecialVariables.Action.ScriptBody}' property to a non-empty script, " +
                $"or remove this action / disable this step if it is no longer needed.");

        return scriptBody;
    }

    private async Task<GitScript> ReadGitScriptAsync(ActionExecutionContext ctx, string actionName, string stepName, CancellationToken ct)
    {
        var repositoryUrl = ctx.Action?.GetProperty(SpecialVariables.Action.GitRepositoryUrl);
        var reference = ctx.Action?.GetProperty(SpecialVariables.Action.GitReference);
        var scriptPath = ctx.Action?.GetProperty(SpecialVariables.Action.ScriptPath);

        if (string.IsNullOrWhiteSpace(repositoryUrl))
            throw new DeploymentValidationException(
                $"RunScript action '{actionName}' in step '{stepName}' reads its script from Git but has no " +
                $"'{SpecialVariables.Action.GitRepositoryUrl}'.");

        if (string.IsNullOrWhiteSpace(scriptPath))
            throw new DeploymentValidationException(
                $"RunScript action '{actionName}' in step '{stepName}' reads its script from Git but has no " +
                $"'{SpecialVariables.Action.ScriptPath}'.");

        try
        {
            return await gitScriptSourceReader.ReadAsync(repositoryUrl, string.IsNullOrWhiteSpace(reference) ? "main" : reference, scriptPath, ct).ConfigureAwait(false);
        }
        catch (DeploymentValidationException ex)
        {
            throw new DeploymentValidationException($"RunScript action '{actionName}' in step '{stepName}': {ex.Message}");
        }
    }

    private string ReadPackageScript(ActionExecutionContext ctx, string actionName, string stepName)
    {
        if (string.Equals(ctx.Step?.PackageRequirement, SpecialVariables.PackageRequirements.BeforePackageAcquisition, StringComparison.OrdinalIgnoreCase))
            throw new DeploymentValidationException($"RunScript action '{actionName}' in step '{stepName}' uses a package and must run after package acquisition.");

        var packageId = ctx.Action?.GetProperty(SpecialVariables.Action.PackageId);
        var scriptFileName = ctx.Action?.GetProperty(SpecialVariables.Action.ScriptFileName);

        if (string.IsNullOrWhiteSpace(packageId))
            throw new DeploymentValidationException(
                $"RunScript action '{actionName}' in step '{stepName}' reads its script from a package but has no " +
                $"'{SpecialVariables.Action.PackageId}'.");

        if (string.IsNullOrWhiteSpace(scriptFileName))
            throw new DeploymentValidationException(
                $"RunScript action '{actionName}' in step '{stepName}' reads its script from a package but has no " +
                $"'{SpecialVariables.Action.ScriptFileName}'.");

        if (!ctx.AcquiredPackagePaths.TryGetValue(packageId, out var packageFilePath) || string.IsNullOrWhiteSpace(packageFilePath))
            throw new DeploymentValidationException(
                $"RunScript action '{actionName}' in step '{stepName}' needs package '{packageId}', but it was not acquired for this release. " +
                $"Select a version of '{packageId}' on the process's package list.");

        try
        {
            return _packageScriptSourceReader.Read(packageFilePath, scriptFileName);
        }
        catch (DeploymentValidationException ex)
        {
            throw new DeploymentValidationException($"RunScript action '{actionName}' in step '{stepName}': {ex.Message}");
        }
    }

    internal static ScriptSyntax ResolvePlanningSyntax(DeploymentActionDto action)
        => ResolveSyntax(action, RunScriptSourceConfiguration.GetConfiguredSource(action));

    private static ScriptSyntax ResolveSyntax(DeploymentActionDto action, string source)
    {
        if (!string.IsNullOrWhiteSpace(action.GetProperty(SpecialVariables.Action.ScriptSyntax)))
            return ScriptSyntaxHelper.ResolveSyntax(action);

        var fileName = source switch
        {
            SpecialVariables.ScriptSources.GitRepository => action.GetProperty(SpecialVariables.Action.ScriptPath),
            SpecialVariables.ScriptSources.Package => action.GetProperty(SpecialVariables.Action.ScriptFileName),
            _ => null
        };

        return ScriptSyntaxHelper.InferFromFileName(fileName) ?? ScriptSyntax.Bash;
    }

    private static IReadOnlyList<DeploymentFile> VariablesFileOf(ActionExecutionContext ctx)
    {
        var prefix = ctx.Action.GetProperty(SpecialVariables.Action.ScriptVariablesFilePrefix);

        return string.IsNullOrWhiteSpace(prefix) ? [] : [ScriptVariablesFile.Build(prefix.Trim(), ctx.Variables)];
    }
}
