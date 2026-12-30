using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.Authorization.Exceptions;
using Squid.Core.Services.Git;
using Squid.Core.Services.Git.Exceptions;
using Squid.Core.Services.ProjectTriggers.Actions;
using Squid.Core.Services.ProjectTriggers.Exceptions;
using Squid.Core.Services.ProjectTriggers.Runtime;
using Squid.Core.Settings.Git;
using Squid.Message.Enums;
using Squid.Message.Json;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.Core.Services.ProjectTriggers.GitRepositories;

public sealed class GitRepositoryTriggerHandler(IGitRepositoryClient client, ITriggerReleasePackageResolver packages,
    GitSourceSetting setting, TimeProvider time = null)
    : IProjectTriggerHandler, IProjectTriggerPollingSource, IProjectTriggerWriteValidator
{
    private const int MaxConcurrentReads = 4;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    public TimeSpan AdditionalReadBudget => setting.CommandTimeout;
    public string TriggerType => ProjectTriggerTypes.GitRepository;
    public string SourceKey => "git-repositories";
    public IReadOnlyList<string> ActionTypes { get; } = [ProjectTriggerActions.CreateRelease];

    public Task<TriggerResourceScope> ValidateAsync(ProjectTriggerDefinition definition, CancellationToken ct)
        => Task.FromResult(new TriggerResourceScope(ChannelId: GitRepositoryTriggerConfiguration.Read(definition.ConfigurationJson).ChannelId));

    public async Task ValidateForWriteAsync(ProjectTriggerDefinition definition, CancellationToken ct)
    {
        var configuration = GitRepositoryTriggerConfiguration.Read(definition.ConfigurationJson);
        foreach (var repository in configuration.Repositories)
            await client.ValidateAsync(Request(repository, definition), ct).ConfigureAwait(false);

        try
        {
            await packages.LoadInputsAsync(definition, new TriggerActionPlan { ChannelId = configuration.ChannelId }, ct).ConfigureAwait(false);
        }
        catch (TriggerActionRejectedException ex)
        {
            throw new ProjectTriggerConfigurationException(ex.Message);
        }
    }

    public async Task<TriggerObservation> PollAsync(ProjectTriggerDefinition definition, string cursor, DateTimeOffset now, CancellationToken ct)
    {
        var configuration = GitRepositoryTriggerConfiguration.Read(definition.ConfigurationJson);
        var previous = ReadCursor(cursor);
        // Reserve time for queued repositories even if every initial read hangs.
        var batches = (configuration.Repositories.Length + MaxConcurrentReads - 1) / MaxConcurrentReads;
        var readBudget = AdditionalReadBudget / batches;
        using var gate = new SemaphoreSlim(MaxConcurrentReads);
        var observations = await Task.WhenAll(configuration.Repositories.Select(async repository =>
        {
            var identity = Identity(repository);
            var commit = PreviousCommit(previous, identity, repository);
            await gate.WaitAsync(ct).ConfigureAwait(false);
            using var timeout = new CancellationTokenSource(readBudget, _time);
            using var read = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            try
            {
                var request = Request(repository, definition) with { MatchPath = GitPathFilter.CreateMatcher(repository) };
                var snapshot = await client.ReadAsync(request, commit, read.Token).ConfigureAwait(false);
                return new RepositoryObservation(identity, repository.Branch, snapshot.Commit, snapshot.HasMatchingChanges, snapshot.BaselineReset);
            }
            catch (GitSourceException ex)
            {
                return new RepositoryObservation(identity, repository.Branch, Failure: ex.Kind, Host: ex.Host);
            }
            catch (PermissionDeniedException ex) when (ex.Permission == Permission.AccountView)
            {
                return new RepositoryObservation(identity, repository.Branch, AccessDenied: true);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                return new RepositoryObservation(identity, repository.Branch, Failure: GitSourceErrorKind.TimedOut);
            }
            finally { gate.Release(); }
        })).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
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
        var failures = new List<string>();
        for (var index = 0; index < configuration.Repositories.Length; index++)
        {
            var repository = configuration.Repositories[index];
            var identity = Identity(repository);
            var legacyIdentity = LegacyIdentity(repository);
            var found = observations.Single(o => o.Identity == identity || o.Identity == legacyIdentity);
            var old = PreviousCommit(previous, identity, repository);
            if (found.Branch != repository.Branch) throw new ArgumentException("Invalid Git branch observation.");
            if (found.AccessDenied || found.Failure.HasValue)
            {
                if (old != null) next.Add(identity, old);
                var reason = found.AccessDenied ? "Source check authorization was denied."
                    : GitSourceException.MessageOf(found.Failure.Value, found.Host);
                failures.Add(configuration.Repositories.Length == 1 ? reason : $"Repository #{index + 1}: {reason}");
                continue;
            }
            if (!GitNames.IsCommit(found.Commit) || found.HasMatchingChanges == null)
                throw new ArgumentException("Invalid Git commit observation.");
            next.Add(identity, found.Commit);
            if (old == null || string.Equals(old, found.Commit, StringComparison.OrdinalIgnoreCase)) continue;
            var evidence = JsonSerializer.Serialize(new
            {
                repository = identity,
                repositoryUrl = GitRepositoryTriggerConfiguration.NormalizeUrl(repository.Url),
                branch = found.Branch,
                commit = found.Commit,
                previousCommit = old
            });
            // Keep occurrence keys compatible with earlier runs for the stored configuration.
            var key = $"git:{legacyIdentity}:{found.Commit}";
            if (found.BaselineReset)
            {
                occurrences.Add(new TriggerOccurrence($"{key}:baseline:{old}", evidence,
                    SkipReason: "The previous commit is outside the fetched branch history. The Git baseline was reset."));
                continue;
            }
            if (!found.HasMatchingChanges.Value)
            {
                var hasPathFilters = repository.IncludePaths.Length > 0 || repository.ExcludePaths.Length > 0;
                occurrences.Add(new TriggerOccurrence(key, evidence, SkipReason: hasPathFilters
                    ? "No changed file matched the path filters."
                    : "No file changes in commit."));
                continue;
            }
            var plan = new TriggerActionPlan { ChannelId = configuration.ChannelId };
            await packages.PrepareAsync(definition, plan, ct).ConfigureAwait(false);
            occurrences.Add(new TriggerOccurrence(key, evidence, plan));
        }

        if (failures.Count != 0)
            return new TriggerEvaluation(failures.Count == observations.Count ? cursor : JsonSerializer.Serialize(next),
                occurrences, string.Join(" ", failures), _time.GetUtcNow().AddMinutes(1));

        return new TriggerEvaluation(JsonSerializer.Serialize(next), occurrences,
            previous.Count == 0 ? "Git repository baseline recorded." : occurrences.Count == 0 ? "No new Git commits." : "New Git commits evaluated.",
            _time.GetUtcNow().AddMinutes(3));
    }

    public async Task<TriggerPreExecutionResult> PrepareExecutionAsync(
        ProjectTriggerDefinition definition, ProjectTriggerRun run,
        TriggerActionPlan plan, CancellationToken ct)
    {
        var configuration = GitRepositoryTriggerConfiguration.Read(definition.ConfigurationJson);
        using var evidence = JsonDocument.Parse(run.EvidenceJson);
        var identity = EvidenceString(evidence.RootElement, "repository");
        var repository = configuration.Repositories.FirstOrDefault(candidate => Identity(candidate) == identity || LegacyIdentity(candidate) == identity);
        if (repository == null)
            return TriggerPreExecutionResult.Skip("The observed Git repository is no longer configured.");

        await client.ValidateAsync(Request(repository, definition), ct).ConfigureAwait(false);
        return TriggerPreExecutionResult.Continue();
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
        => new(GitRepositoryTriggerConfiguration.NormalizeUrl(repository.Url), repository.Branch, repository.AccountId, definition.SpaceId);

    internal static string Identity(GitRepositoryTriggerRepository repository)
        => HashIdentity(GitRepositoryTriggerConfiguration.NormalizeUrl(repository.Url), repository.Branch);

    private static string LegacyIdentity(GitRepositoryTriggerRepository repository)
        => HashIdentity(repository.Url, repository.Branch);

    private static string HashIdentity(string url, string branch)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url + "\n" + branch))).ToLowerInvariant();

    private static string PreviousCommit(Dictionary<string, string> cursor, string identity, GitRepositoryTriggerRepository repository)
        => cursor.TryGetValue(identity, out var commit) ? commit : cursor.GetValueOrDefault(LegacyIdentity(repository));

    private static Dictionary<string, string> ReadCursor(string cursor) => string.IsNullOrEmpty(cursor)
        ? new(StringComparer.Ordinal) : JsonSerializer.Deserialize<Dictionary<string, string>>(cursor) ?? throw new ArgumentException("Invalid Git cursor.");
    private sealed record RepositoryObservation(string Identity, string Branch, string Commit = null, bool? HasMatchingChanges = null,
        bool BaselineReset = false, GitSourceErrorKind? Failure = null, bool AccessDenied = false, string Host = null);
}
