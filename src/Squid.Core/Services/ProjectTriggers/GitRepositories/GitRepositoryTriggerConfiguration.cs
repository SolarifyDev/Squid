using System.Text.Json;
using System.Text.RegularExpressions;
using Squid.Core.Services.Git;
using Squid.Core.Services.ProjectTriggers.Exceptions;
using Squid.Message.Json;

namespace Squid.Core.Services.ProjectTriggers.GitRepositories;

public sealed class GitRepositoryTriggerConfiguration
{
    internal const int MaxPathFilters = 100;
    public int SchemaVersion { get; set; } = 1;
    public int ChannelId { get; set; }
    public bool? UseDefaultReleaseVersioning { get; set; }
    public GitRepositoryTriggerRepository[] Repositories { get; set; } = [];

    internal static GitRepositoryTriggerConfiguration Read(string json)
    {
        ProjectTriggerConfiguration.Validate(json);
        try
        {
            using var document = JsonDocument.Parse(json);
            var configuration = document.RootElement.Deserialize<GitRepositoryTriggerConfiguration>(SquidJsonDefaults.CaseInsensitive);
            if (configuration == null || configuration.ChannelId <= 0 || configuration.Repositories == null
                || configuration.Repositories.Length is < 1 or > 10
                || document.RootElement.EnumerateObject().Any(p => !Fields.Contains(p.Name)))
                throw new ProjectTriggerConfigurationException("Git triggers require a Channel and between one and ten repositories.");

            var identities = new HashSet<string>(StringComparer.Ordinal);
            foreach (var repository in configuration.Repositories)
            {
                if (repository == null || !GitNames.TryParseUrl(repository.Url, out _) || !GitNames.IsShortReference(repository.Branch)
                    || repository.AccountId is <= 0 || repository.IncludePaths == null || repository.ExcludePaths == null
                    || !identities.Add(NormalizeUrl(repository.Url) + "\n" + repository.Branch))
                    throw new ProjectTriggerConfigurationException("Git repositories require a unique HTTPS URL, branch and optional positive account ID.");
                if (repository.IncludePaths.Length > MaxPathFilters || repository.ExcludePaths.Length > MaxPathFilters)
                    throw new ProjectTriggerConfigurationException($"Each Git repository supports up to {MaxPathFilters} include and {MaxPathFilters} exclude path patterns.");
                foreach (var pattern in repository.IncludePaths.Concat(repository.ExcludePaths)) GitPathFilter.Compile(pattern);
            }
            foreach (var repository in document.RootElement.EnumerateObject().Single(p => p.Name.Equals("repositories", StringComparison.OrdinalIgnoreCase)).Value.EnumerateArray())
                if (repository.EnumerateObject().Any(p => !RepositoryFields.Contains(p.Name)))
                    throw new ProjectTriggerConfigurationException("Unknown Git repository configuration field.");
            return configuration;
        }
        catch (JsonException) { throw new ProjectTriggerConfigurationException("Invalid Git repository trigger configuration."); }
    }

    internal static string NormalizeUrl(string url)
    {
        var trimmed = url.Trim().TrimEnd('/');

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return trimmed;

        var builder = new UriBuilder(uri)
        {
            Scheme = uri.Scheme.ToLowerInvariant(),
            Host = uri.Host.ToLowerInvariant(),
            Port = uri.IsDefaultPort ? -1 : uri.Port
        };

        return builder.Uri.AbsoluteUri.TrimEnd('/');
    }

    private static readonly HashSet<string> Fields = new(StringComparer.OrdinalIgnoreCase) { "schemaVersion", "channelId", "useDefaultReleaseVersioning", "repositories" };
    private static readonly HashSet<string> RepositoryFields = new(StringComparer.OrdinalIgnoreCase) { "url", "branch", "accountId", "includePaths", "excludePaths" };
}

public sealed class GitRepositoryTriggerRepository
{
    public string Url { get; set; }
    public string Branch { get; set; }
    public int? AccountId { get; set; }
    public string[] IncludePaths { get; set; } = [];
    public string[] ExcludePaths { get; set; } = [];
}

internal static class GitPathFilter
{
    internal static Func<string, bool> CreateMatcher(GitRepositoryTriggerRepository repository)
    {
        if (repository.IncludePaths.Length == 0 && repository.ExcludePaths.Length == 0) return null;

        var includes = repository.IncludePaths.Select(Compile).ToArray();
        var excludes = repository.ExcludePaths.Select(Compile).ToArray();
        return path => (includes.Length == 0 || includes.Any(p => p.IsMatch(path))) && !excludes.Any(p => p.IsMatch(path));
    }

    internal static Regex Compile(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern) || pattern.Length > 512 || pattern.StartsWith('/') || pattern.Contains('\\'))
            throw new ProjectTriggerConfigurationException("Path patterns must be relative Git paths of at most 512 characters.");
        var expression = new System.Text.StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '*')
            {
                if (i + 1 < pattern.Length && pattern[i + 1] == '*')
                {
                    var startsSegment = i == 0 || pattern[i - 1] == '/';
                    i++;
                    if (i + 1 < pattern.Length && pattern[i + 1] == '/')
                    {
                        i++;
                        expression.Append(startsSegment ? "(?:.*/)?" : ".*/");
                    }
                    else expression.Append(".*");
                }
                else expression.Append("[^/]*");
            }
            else if (c == '?') expression.Append("[^/]");
            else if (c == '[')
            {
                var end = pattern.IndexOf(']', i + 1);
                if (end < 0 || end == i + 1) throw new ProjectTriggerConfigurationException("Invalid path character class.");
                var characters = pattern[(i + 1)..end];
                if (characters.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch == '-')))
                    throw new ProjectTriggerConfigurationException("Path character classes support letters, numbers and ranges.");
                expression.Append('[').Append(characters).Append(']'); i = end;
            }
            else expression.Append(Regex.Escape(c.ToString()));
        }
        expression.Append('$');
        try { return new Regex(expression.ToString(), RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1)); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            throw new ProjectTriggerConfigurationException("Invalid path filter pattern.");
        }
    }
}
