using System.Text.Json;
using System.Text.RegularExpressions;
using Squid.Message.Json;

namespace Squid.Core.Services.ProjectTriggers.GitRepositories;

public sealed class GitRepositoryTriggerConfiguration
{
    public int SchemaVersion { get; set; } = 1;
    public int ChannelId { get; set; }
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
                throw new ArgumentException("Git triggers require a Channel and between one and ten repositories.");

            var identities = new HashSet<string>(StringComparer.Ordinal);
            foreach (var repository in configuration.Repositories)
            {
                if (repository == null || !Uri.TryCreate(repository.Url, UriKind.Absolute, out var uri)
                    || uri.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(uri.UserInfo)
                    || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment)
                    || repository.Url.Length > 2048 || !ValidBranch(repository.Branch)
                    || repository.AccountId is <= 0 || repository.IncludePaths == null || repository.ExcludePaths == null
                    || !identities.Add(repository.Url + "\n" + repository.Branch))
                    throw new ArgumentException("Git repositories require a unique HTTPS URL, branch and optional positive account ID.");
                foreach (var pattern in repository.IncludePaths.Concat(repository.ExcludePaths)) GitPathFilter.Compile(pattern);
            }
            foreach (var repository in document.RootElement.EnumerateObject().Single(p => p.Name.Equals("repositories", StringComparison.OrdinalIgnoreCase)).Value.EnumerateArray())
                if (repository.EnumerateObject().Any(p => !RepositoryFields.Contains(p.Name)))
                    throw new ArgumentException("Unknown Git repository configuration field.");
            return configuration;
        }
        catch (JsonException) { throw new ArgumentException("Invalid Git repository trigger configuration."); }
    }

    internal static bool ValidBranch(string branch) => !string.IsNullOrWhiteSpace(branch) && branch.Length <= 255
        && !branch.StartsWith('-') && !branch.StartsWith('/') && !branch.StartsWith("refs/", StringComparison.Ordinal)
        && !branch.EndsWith('/') && !branch.EndsWith('.') && !branch.Contains("..") && !branch.Contains("@{")
        && branch != "@" && !branch.Split('/').Any(p => p.Length == 0 || p.StartsWith('.') || p.EndsWith(".lock", StringComparison.Ordinal))
        && !branch.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || "~^:?*[\\".Contains(c));

    private static readonly HashSet<string> Fields = new(StringComparer.OrdinalIgnoreCase) { "schemaVersion", "channelId", "repositories" };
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
    internal static bool Matches(GitRepositoryTriggerRepository repository, IEnumerable<string> paths)
    {
        var includes = repository.IncludePaths.Select(Compile).ToArray();
        var excludes = repository.ExcludePaths.Select(Compile).ToArray();
        return paths.Any(path => (includes.Length == 0 || includes.Any(p => p.IsMatch(path))) && !excludes.Any(p => p.IsMatch(path)));
    }

    internal static Regex Compile(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern) || pattern.Length > 512 || pattern.StartsWith('/') || pattern.Contains('\\'))
            throw new ArgumentException("Path patterns must be relative Git paths of at most 512 characters.");
        var expression = new System.Text.StringBuilder("^");
        for (var i = 0; i < pattern.Length; i++)
        {
            var c = pattern[i];
            if (c == '*')
            {
                if (i + 1 < pattern.Length && pattern[i + 1] == '*')
                {
                    i++;
                    if (i + 1 < pattern.Length && pattern[i + 1] == '/') { i++; expression.Append("(?:.*/)?"); }
                    else expression.Append(".*");
                }
                else expression.Append("[^/]*");
            }
            else if (c == '?') expression.Append("[^/]");
            else if (c == '[')
            {
                var end = pattern.IndexOf(']', i + 1);
                if (end < 0 || end == i + 1) throw new ArgumentException("Invalid path character class.");
                var characters = pattern[(i + 1)..end];
                if (characters.Any(ch => !(char.IsAsciiLetterOrDigit(ch) || ch == '-')))
                    throw new ArgumentException("Path character classes support letters, numbers and ranges.");
                expression.Append('[').Append(characters).Append(']'); i = end;
            }
            else expression.Append(Regex.Escape(c.ToString()));
        }
        expression.Append('$');
        try { return new Regex(expression.ToString(), RegexOptions.CultureInvariant | RegexOptions.NonBacktracking, TimeSpan.FromSeconds(1)); }
        catch (ArgumentException) { throw new ArgumentException("Invalid path filter pattern."); }
    }
}
