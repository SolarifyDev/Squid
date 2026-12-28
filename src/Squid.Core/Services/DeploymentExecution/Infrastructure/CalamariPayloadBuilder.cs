using Squid.Core.Services.Common;
using Squid.Message.Models.Deployments.Execution;
using Squid.Core.Services.DeploymentExecution.Packages;
using Squid.Core.Services.DeploymentExecution.Script;
using Squid.Message.Constants;

namespace Squid.Core.Services.DeploymentExecution.Infrastructure;

public sealed class CalamariPayloadBuilder : ICalamariPayloadBuilder
{
    private readonly IYamlNuGetPacker _yamlNuGetPacker;

    public CalamariPayloadBuilder(IYamlNuGetPacker yamlNuGetPacker)
    {
        _yamlNuGetPacker = yamlNuGetPacker;
    }

    public CalamariPayload Build(ScriptExecutionRequest request)
        => Build(request, ScriptSyntax.PowerShell);

    public CalamariPayload Build(ScriptExecutionRequest request, ScriptSyntax syntax)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.PayloadKind == PayloadKind.PackageArchive)
            return BuildPackageArchive(request, syntax);

        var packageBytes = request.DeploymentFiles.Any()
            ? _yamlNuGetPacker.CreateNuGetPackageFromYamlBytes(request.DeploymentFiles.ToLegacyDictionary())
            : Array.Empty<byte>();

        var (variableBytes, sensitiveBytes, password) =
            ScriptExecutionHelper.CreateVariableFileContents(request.Variables, request.SensitiveFormat);

        var templateName = syntax == ScriptSyntax.Bash ? "DeployByCalamari.sh" : "DeployByCalamari.ps1";

        return new CalamariPayload
        {
            PackageFileName = $"squid.{request.ReleaseVersion}.nupkg",
            PackageBytes = packageBytes,
            VariableBytes = variableBytes,
            SensitiveBytes = sensitiveBytes,
            SensitivePassword = password,
            TemplateBody = UtilService.GetEmbeddedScriptContent(templateName)
        };
    }

    private static CalamariPayload BuildPackageArchive(ScriptExecutionRequest request, ScriptSyntax syntax)
    {
        var pkg = request.PackageReferences?.FirstOrDefault()
            ?? throw new InvalidOperationException("PackageArchive payload requires PackageReferences.");

        if (string.IsNullOrWhiteSpace(pkg.LocalPath) || !File.Exists(pkg.LocalPath))
            throw new InvalidOperationException($"Package archive path is missing or does not exist: '{pkg.LocalPath}'.");

        var packageBytes = File.ReadAllBytes(pkg.LocalPath);
        var (variableBytes, sensitiveBytes, password) =
            ScriptExecutionHelper.CreateVariableFileContents(request.Variables, request.SensitiveFormat);

        var templateName = syntax == ScriptSyntax.Bash ? "DeployPackageByCalamari.sh" : "DeployPackageByCalamari.ps1";

        return new CalamariPayload
        {
            PackageFileName = Path.GetFileName(pkg.LocalPath),
            PackageBytes = packageBytes,
            VariableBytes = variableBytes,
            SensitiveBytes = sensitiveBytes,
            SensitivePassword = password,
            TemplateBody = AskFirst(request, pkg.LocalPath, syntax) + UtilService.GetEmbeddedScriptContent(templateName)
        };
    }

    // An older agent runs the package's scripts whatever the step says. Whether it is one is asked only when there is something it could run, so nearly every package is sent as it always was.
    private static string AskFirst(ScriptExecutionRequest request, string archivePath, ScriptSyntax syntax)
    {
        if (!IsFalse(ValueOf(request, SpecialVariables.Action.PackageRunScripts)) || !MayHaveScripts(request, archivePath)) return string.Empty;

        return UtilService.GetEmbeddedScriptContent(syntax == ScriptSyntax.Bash ? "AskCalamariToLeavePackageScriptsOut.sh" : "AskCalamariToLeavePackageScriptsOut.ps1");
    }

    // A folder of the person's own may still hold a script of an earlier package.
    private static bool MayHaveScripts(ScriptExecutionRequest request, string archivePath)
    {
        return ValueOf(request, SpecialVariables.Action.InstallationDirectoryMode) == "Custom" || PackageScripts.FindIn(archivePath) is not { Count: 0 };
    }

    private static bool IsFalse(string value) => bool.TryParse(value, out var flag) && !flag;

    private static string ValueOf(ScriptExecutionRequest request, string name) => request.Variables?.Find(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase))?.Value;
}
