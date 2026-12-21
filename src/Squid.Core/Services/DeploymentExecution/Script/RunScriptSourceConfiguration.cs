using Squid.Core.Extensions;
using Squid.Core.Services.DeploymentExecution.Exceptions;
using Squid.Core.Services.DeploymentExecution.Handlers;
using Squid.Core.Services.Git;
using Squid.Message.Constants;
using Squid.Message.Models.Deployments.Process;

namespace Squid.Core.Services.DeploymentExecution.Script;

/// <summary>A feed that a Run Script action names, and whether the script itself is read out of that feed's package archive.</summary>
internal readonly record struct ScriptPackageFeed(int FeedId, bool RequiresArchiveFeed);

internal static class RunScriptSourceConfiguration
{
    internal static string GetConfiguredSource(DeploymentActionDto action) => GetConfiguredSource(key => action.GetProperty(key));

    internal static string GetConfiguredSource(CreateOrUpdateDeploymentActionModel action) => GetConfiguredSource(key => ReadProperty(action, key));

    internal static bool MayReadPackage(CreateOrUpdateDeploymentActionModel action) => MayReadPackage(key => ReadProperty(action, key));

    internal static bool MayReadPackage(DeploymentActionDto action) => MayReadPackage(key => action.GetProperty(key));

    private static bool MayReadPackage(Func<string, string> read) => GetConfiguredSource(read) == SpecialVariables.ScriptSources.Package
        || (IsVariableExpression(read(SpecialVariables.Action.ScriptSource)) && !string.IsNullOrWhiteSpace(read(SpecialVariables.Action.ScriptFileName)));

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

    /// <summary>
    /// Validates the literal Run Script settings of a saved action and returns the package feed it names, when it names one. The Git settings are
    /// checked here too. The space of the feed is checked separately, for every source: an inline or variable source must not keep a feed from
    /// another space.
    /// </summary>
    internal static ScriptPackageFeed? ValidateAndGetPackageFeed(CreateOrUpdateDeploymentActionModel action)
    {
        if (!string.Equals(action.ActionType, SpecialVariables.ActionTypes.Script, StringComparison.OrdinalIgnoreCase)) return null;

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

        var requiresArchive = MayReadPackage(action);
        if (requiresArchive)
        {
            var file = ConcreteValue(action, SpecialVariables.Action.ScriptFileName);
            if (file != null && !PackageScriptSourceReader.TryNormalizeScriptPath(file, out _))
                throw new DeploymentValidationException("The package script path must be a relative path inside the package.");
        }
        var feed = ConcreteValue(action, SpecialVariables.Action.PackageFeedId);
        if (feed == null) return null;

        if (!int.TryParse(feed, out var feedId) || feedId <= 0)
        {
            if (requiresArchive)
                throw new DeploymentValidationException("A package-sourced Run Script needs a positive package feed ID.");

            // Only a positive literal feed names a feed to check; a variable or malformed value is resolved at execution.
            return null;
        }

        return new ScriptPackageFeed(feedId, requiresArchive);
    }

    private static bool IsVariableExpression(string value) => value?.Contains("#{", StringComparison.Ordinal) == true;

    private static string ConcreteValue(CreateOrUpdateDeploymentActionModel action, string propertyName)
    {
        var value = ReadProperty(action, propertyName)?.Trim();

        // The existing action spec handles missing fields; variable values are checked once expanded for execution.
        return string.IsNullOrWhiteSpace(value) || IsVariableExpression(value) ? null : value;
    }

    private static string ReadProperty(CreateOrUpdateDeploymentActionModel action, string propertyName)
    {
        var values = (action.Properties ?? []).Where(property => string.Equals(property?.PropertyName, propertyName, StringComparison.OrdinalIgnoreCase))
            .Select(property => property.PropertyValue).Distinct(StringComparer.Ordinal).Take(2).ToList();

        if (values.Count > 1)
            throw new DeploymentValidationException($"Run Script has conflicting values for '{propertyName}'.");

        return values.FirstOrDefault();
    }
}
