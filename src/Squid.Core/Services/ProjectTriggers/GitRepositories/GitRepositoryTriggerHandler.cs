using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Squid.Core.Services.ProjectTriggers.Actions;
using Squid.Core.Services.ProjectTriggers.Runtime;
using Squid.Message.Json;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.Core.Services.ProjectTriggers.GitRepositories;

public sealed class GitRepositoryTriggerHandler(IGitRepositoryClient client, ITriggerReleasePackageResolver packages)
    : IProjectTriggerHandler, IProjectTriggerPollingSource
{
    public string TriggerType => ProjectTriggerTypes.GitRepository;
    public string SourceKey => "git-repositories";
    public IReadOnlyList<string> ActionTypes { get; } = [ProjectTriggerActions.CreateRelease];

    public async Task<TriggerResourceScope> ValidateAsync(ProjectTriggerDefinition definition, CancellationToken ct)
    {
        var configuration = GitRepositoryTriggerConfiguration.Read(definition.ConfigurationJson);
        foreach (var repository in configuration.Repositories)
            await client.ValidateAsync(Request(repository, definition), ct).ConfigureAwait(false);
        return new TriggerResourceScope(ChannelId: configuration.ChannelId);
    }

    public async Task<TriggerObservation> PollAsync(ProjectTriggerDefinition definition, string cursor, DateTimeOffset now, CancellationToken ct)
    {
        var configuration = GitRepositoryTriggerConfiguration.Read(definition.ConfigurationJson);
        var previous = ReadCursor(cursor);
        var observations = new List<RepositoryObservation>();
        foreach (var repository in configuration.Repositories)
        {
            var identity = Identity(repository);
            previous.TryGetValue(identity, out var commit);
            var snapshot = await client.ReadAsync(Request(repository, definition), commit, ct).ConfigureAwait(false);
            observations.Add(new RepositoryObservation(identity, repository.Branch, snapshot.Commit, snapshot.ChangedPaths));
        }
        return new TriggerObservation(SourceKey, JsonSerializer.Serialize(observations), now);
    }

    public async Task<TriggerEvaluation> EvaluateAsync(ProjectTriggerDefinition definition, TriggerObservation observation, string cursor, CancellationToken ct)
    {
        var configuration = GitRepositoryTriggerConfiguration.Read(definition.ConfigurationJson);
        var previous = ReadCursor(cursor);
        var observations = JsonSerializer.Deserialize<List<RepositoryObservation>>(observation.EvidenceJson, SquidJsonDefaults.CaseInsensitive)
            ?? throw new ArgumentException("Git observation is required.");
        if (observation.SourceKey != SourceKey || observations.Count != configuration.Repositories.Length)
            throw new ArgumentException("Git observation does not match the configured repositories.");
        var next = new Dictionary<string, string>(StringComparer.Ordinal);
        var occurrences = new List<TriggerOccurrence>();
        foreach (var repository in configuration.Repositories)
        {
            var identity = Identity(repository);
            var found = observations.Single(o => o.Identity == identity);
            if (found.Branch != repository.Branch || !IsCommit(found.Commit) || found.ChangedPaths == null)
                throw new ArgumentException("Invalid Git commit observation.");
            next.Add(identity, found.Commit);
            if (!previous.TryGetValue(identity, out var old) || old == found.Commit) continue;
            var evidence = JsonSerializer.Serialize(new
            {
                repository = identity,
                repositoryUrl = repository.Url,
                branch = found.Branch,
                commit = found.Commit,
                previousCommit = old
            });
            var key = $"git:{identity}:{found.Commit}";
            var matches = GitPathFilter.Matches(repository, found.ChangedPaths);
            if (!matches)
            {
                occurrences.Add(new TriggerOccurrence(key, evidence, SkipReason: "No changed file matched the path filters."));
                continue;
            }
            var plan = new TriggerActionPlan { ChannelId = configuration.ChannelId };
            await packages.PrepareAsync(definition, plan, ct).ConfigureAwait(false);
            occurrences.Add(new TriggerOccurrence(key, evidence, plan));
        }
        return new TriggerEvaluation(JsonSerializer.Serialize(next), occurrences,
            previous.Count == 0 ? "Git repository baseline recorded." : occurrences.Count == 0 ? "No new Git commits." : "New Git commits evaluated.",
            observation.ObservedAt.AddMinutes(3));
    }

    public void EnrichHistoryItem(ProjectTriggerRunDto model, string evidenceJson, string actionPlanJson)
    {
        if (string.IsNullOrWhiteSpace(evidenceJson)) return;

        try
        {
            using var evidence = JsonDocument.Parse(evidenceJson);
            if (evidence.RootElement.ValueKind != JsonValueKind.Object) return;
            model.GitBranch = EvidenceString(evidence.RootElement, "branch");
            model.GitCommit = EvidenceString(evidence.RootElement, "commit");
            model.GitRepositoryKey = EvidenceString(evidence.RootElement, "repository");
            model.GitRepositoryUrl = EvidenceString(evidence.RootElement, "repositoryUrl");
        }
        catch (JsonException)
        {
            // Keep the rest of the history row readable if its old evidence cannot be parsed.
        }
    }

    private static string EvidenceString(JsonElement evidence, string name)
        => evidence.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static GitRepositoryReadRequest Request(GitRepositoryTriggerRepository repository, ProjectTriggerDefinition definition)
        => new(repository.Url, repository.Branch, repository.AccountId, definition.SpaceId);
    internal static string Identity(GitRepositoryTriggerRepository repository)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(repository.Url + "\n" + repository.Branch))).ToLowerInvariant();
    private static bool IsCommit(string value) => value != null && value.Length is 40 or 64 && value.All(char.IsAsciiHexDigit);
    private static Dictionary<string, string> ReadCursor(string cursor) => string.IsNullOrEmpty(cursor)
        ? new(StringComparer.Ordinal) : JsonSerializer.Deserialize<Dictionary<string, string>>(cursor) ?? throw new ArgumentException("Invalid Git cursor.");
    private sealed record RepositoryObservation(string Identity, string Branch, string Commit, string[] ChangedPaths);
}
