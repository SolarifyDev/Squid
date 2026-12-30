using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Git;
using Squid.Message.Constants;
using Squid.Message.Enums;
using Squid.Message.Requests.ProjectTriggers;

namespace Squid.Core.Services.ProjectTriggers.GitRepositories;

public interface IGitTriggerSourceService : IScopedDependency
{
    Task<IReadOnlyList<GitTriggerSourceItem>> ListAsync(
        int projectId, int spaceId, string keyword, CancellationToken ct);
}

/// <summary>
/// Reads the Git repository sources a project's deployment process references through action or step properties.
/// Engine has no dedicated Git repository entity, so properties are the only server-side source of truth.
/// </summary>
public sealed class GitTriggerSourceService : IGitTriggerSourceService
{
    private const string RepositoryUrlProperty = "Squid.Action.Git.RepositoryUrl";
    private const string RepositoryReferenceProperty = "Squid.Action.Git.Reference";

    private static readonly string[] RepositoryUrlSuffixes = [".Git.RepositoryUrl"];
    private static readonly string[] RepositoryUrlShortNames = ["Git.RepositoryUrl", "GitRepositoryUrl", "RepositoryUrl"];
    private static readonly string[] ReferenceSuffixes = [".Git.Reference"];
    private static readonly string[] ReferenceShortNames = ["GitReference"];

    private readonly IRepository _repository;

    public GitTriggerSourceService(IRepository repository)
    {
        _repository = repository;
    }

    public async Task<IReadOnlyList<GitTriggerSourceItem>> ListAsync(
        int projectId, int spaceId, string keyword, CancellationToken ct)
    {
        var processId = await (from project in _repository.QueryNoTracking<Project>()
                               join process in _repository.QueryNoTracking<DeploymentProcess>()
                                   on project.DeploymentProcessId equals process.Id
                               where project.Id == projectId && project.SpaceId == spaceId
                                   && process.ProjectId == project.Id && process.SpaceId == project.SpaceId
                                   && process.ProcessKind == DeploymentProcessKind.ProjectDeployment && process.OwnerId == null
                               select (int?)process.Id).SingleOrDefaultAsync(ct).ConfigureAwait(false);

        if (processId == null) return [];

        var steps = await _repository.QueryNoTracking<DeploymentStep>()
            .Where(s => s.ProcessId == processId && !s.IsDisabled)
            .OrderBy(s => s.StepOrder).ThenBy(s => s.Id)
            .ToListAsync(ct).ConfigureAwait(false);

        if (steps.Count == 0) return [];

        var stepIds = steps.Select(s => s.Id).ToArray();
        var actions = await _repository.QueryNoTracking<DeploymentAction>()
            .Where(a => stepIds.Contains(a.StepId) && !a.IsDisabled)
            .OrderBy(a => a.ActionOrder).ThenBy(a => a.Id)
            .ToListAsync(ct).ConfigureAwait(false);

        if (actions.Count == 0) return [];

        var actionIds = actions.Select(a => a.Id).ToArray();
        var actionProperties = await _repository.QueryNoTracking<DeploymentActionProperty>()
            .Where(p => actionIds.Contains(p.ActionId))
            .ToListAsync(ct).ConfigureAwait(false);
        var stepProperties = await _repository.QueryNoTracking<DeploymentStepProperty>()
            .Where(p => stepIds.Contains(p.StepId))
            .ToListAsync(ct).ConfigureAwait(false);

        var actionsByStep = actions.ToLookup(a => a.StepId);
        var actionPropertiesByAction = actionProperties.ToLookup(p => p.ActionId);
        var stepPropertiesByStep = stepProperties.ToLookup(p => p.StepId);
        var sources = new Dictionary<string, SourceBuilder>(StringComparer.Ordinal);

        foreach (var step in steps)
        {
            var stepValues = stepPropertiesByStep[step.Id]
                .Select(p => (p.PropertyName, p.PropertyValue)).ToList();

            foreach (var action in actionsByStep[step.Id])
            {
                var values = actionPropertiesByAction[action.Id]
                    .Select(p => (p.PropertyName, p.PropertyValue)).ToList();

                var scriptSource = values.FirstOrDefault(p => string.Equals(p.PropertyName,
                    SpecialVariables.Action.ScriptSource, StringComparison.OrdinalIgnoreCase)).PropertyValue?.Trim();
                if (string.Equals(scriptSource, "Inline", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(scriptSource, "Package", StringComparison.OrdinalIgnoreCase)) continue;

                var url = ReadProperty(values, RepositoryUrlProperty, RepositoryUrlSuffixes, RepositoryUrlShortNames)
                    ?? ReadProperty(stepValues, RepositoryUrlProperty, RepositoryUrlSuffixes, RepositoryUrlShortNames);

                if (string.IsNullOrWhiteSpace(url)) continue;
                url = GitRepositoryTriggerConfiguration.NormalizeUrl(url);
                // Never expose or search raw values from unsupported sources, even as unavailable metadata.
                var supported = GitNames.TryParseUrl(url, out _);
                if (!supported && Uri.TryCreate(url, UriKind.Absolute, out var address)
                    && (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp)) continue;

                var branch = (ReadProperty(values, RepositoryReferenceProperty, ReferenceSuffixes, ReferenceShortNames)
                    ?? ReadProperty(stepValues, RepositoryReferenceProperty, ReferenceSuffixes, ReferenceShortNames))?.Trim();
                if (!supported) url = null;
                if (!supported || !GitNames.IsShortReference(branch)) branch = null;
                var key = supported ? url + "\n" + branch : $"unavailable:{action.Id}";

                if (!sources.TryGetValue(key, out var source))
                    sources.Add(key, source = new SourceBuilder(url, branch));

                source.Add(action, step);
            }
        }

        return sources.Values
            .Where(s => Matches(s, keyword))
            .Select(s => s.Build())
            .ToList();
    }

    private static string ReadProperty(
        IReadOnlyList<(string Name, string Value)> properties, string exactName, string[] suffixes, string[] shortNames)
    {
        var exact = properties.FirstOrDefault(p => string.Equals(p.Name, exactName, StringComparison.OrdinalIgnoreCase)).Value;
        if (!string.IsNullOrWhiteSpace(exact)) return exact;

        var suffix = properties.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.Value) &&
            p.Name != null && suffixes.Any(s => p.Name.EndsWith(s, StringComparison.OrdinalIgnoreCase))).Value;
        if (!string.IsNullOrWhiteSpace(suffix)) return suffix;

        return properties.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p.Value) &&
            shortNames.Any(s => string.Equals(p.Name, s, StringComparison.OrdinalIgnoreCase))).Value;
    }

    private static bool Matches(SourceBuilder source, string keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword)) return true;

        return Contains(source.Url, keyword) || Contains(source.Branch, keyword)
            || source.Values.Any(v => Contains(v.StepName, keyword) || Contains(v.ActionName, keyword));
    }

    private static bool Contains(string value, string keyword)
        => value != null && value.Contains(keyword.Trim(), StringComparison.OrdinalIgnoreCase);

    private sealed class SourceBuilder
    {
        public SourceBuilder(string url, string branch)
        {
            Url = url;
            Branch = branch;
        }

        public string Url { get; }

        public string Branch { get; }

        public List<(int StepId, string StepName, int ActionId, string ActionName)> Values { get; } = new();

        public void Add(DeploymentAction action, DeploymentStep step)
        {
            if (!Values.Any(v => v.ActionId == action.Id))
                Values.Add((step.Id, step.Name, action.Id, action.Name));
        }

        public GitTriggerSourceItem Build()
        {
            var reason = Url == null ? "Only absolute HTTPS repository URLs are supported."
                : Branch == null ? "Specify a short branch name to watch."
                : null;

            return new GitTriggerSourceItem
            {
                DeploymentActionSlug = $"action-{Values[0].ActionId}",
                DeploymentActionId = Values[0].ActionId,
                DeploymentActionIds = Values.Select(v => v.ActionId).ToList(),
                StepId = Values[0].StepId,
                StepIds = Values.Select(v => v.StepId).Distinct().ToList(),
                StepName = Values[0].StepName,
                StepNames = Values.Select(v => v.StepName).Distinct().ToList(),
                ActionName = Values[0].ActionName,
                ActionNames = Values.Select(v => v.ActionName).Distinct().ToList(),
                GitDependencyName = string.Empty,
                RepositoryUrl = Url,
                DefaultBranch = Branch,
                IsAvailable = reason == null,
                UnavailableReason = reason
            };
        }
    }
}
