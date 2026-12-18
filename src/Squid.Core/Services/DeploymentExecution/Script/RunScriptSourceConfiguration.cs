using Squid.Core.Extensions;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.Git;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Process;

namespace Squid.Core.Services.DeploymentExecution.Script;

internal static class RunScriptSourceConfiguration
{
    internal static string GetConfiguredSource(DeploymentActionDto action) => GetConfiguredSource(key => action.GetProperty(key));

    internal static string GetConfiguredSource(CreateOrUpdateDeploymentActionModel action) => GetConfiguredSource(key => ReadProperty(action, key));

    private static string GetConfiguredSource(Func<string, string> read)
    {
        var source = RunScriptActionHandler.NormalizeSource(read(SpecialVariables.Action.ScriptSource));
        var pathProperty = source switch
        {
            SpecialVariables.ScriptSources.GitRepository => SpecialVariables.Action.ScriptPath,
            SpecialVariables.ScriptSources.Package => SpecialVariables.Action.ScriptFileName,
            _ => null
        };

        // Older engines ran the stored body. The external file keys only exist in steps configured for the new behavior.
        if (pathProperty != null && read(pathProperty) == null && !string.IsNullOrWhiteSpace(read(SpecialVariables.Action.ScriptBody)))
            return SpecialVariables.ScriptSources.Inline;

        return source;
    }

    internal static int? ValidateAndGetPackageFeedId(CreateOrUpdateDeploymentActionModel action)
    {
        if (action.ActionType != SpecialVariables.ActionTypes.Script) return null;

        var source = GetConfiguredSource(action);

        if (source == SpecialVariables.ScriptSources.GitRepository)
        {
            var url = ConcreteValue(action, SpecialVariables.Action.GitRepositoryUrl);
            var reference = ConcreteValue(action, SpecialVariables.Action.GitReference);
            var path = ConcreteValue(action, SpecialVariables.Action.ScriptPath);

            if (url != null && !GitProcess.IsHttpsRepositoryUrl(url))
                throw new DeploymentValidationException("A Git-sourced Run Script needs an absolute HTTPS repository URL without credentials, query or fragment.");
            if (reference != null && !GitProcess.IsShortReference(reference))
                throw new DeploymentValidationException("The Git reference must be a valid branch, tag or commit SHA.");
            if (path != null && !GitScriptSourceReader.TryNormalizeScriptPath(path, out _))
                throw new DeploymentValidationException("The Git script path must be a relative path inside the repository.");
        }

        if (source != SpecialVariables.ScriptSources.Package) return null;

        var file = ConcreteValue(action, SpecialVariables.Action.ScriptFileName);
        if (file != null && !PackageScriptSourceReader.TryNormalizeScriptPath(file, out _))
            throw new DeploymentValidationException("The package script path must be a relative path inside the package.");

        var feed = ConcreteValue(action, SpecialVariables.Action.PackageFeedId);
        if (feed == null) return null;
        if (!int.TryParse(feed, out var feedId) || feedId <= 0)
            throw new DeploymentValidationException("A package-sourced Run Script needs a positive package feed ID.");

        return feedId;
    }

    private static string ConcreteValue(CreateOrUpdateDeploymentActionModel action, string propertyName)
    {
        var value = ReadProperty(action, propertyName)?.Trim();

        // The existing action spec handles missing fields; variable values are checked once expanded for execution.
        return string.IsNullOrWhiteSpace(value) || value.Contains("#{", StringComparison.Ordinal) ? null : value;
    }

    private static string ReadProperty(CreateOrUpdateDeploymentActionModel action, string propertyName) =>
        action.Properties?.LastOrDefault(property => string.Equals(property?.PropertyName, propertyName, StringComparison.OrdinalIgnoreCase))?.PropertyValue;
}
