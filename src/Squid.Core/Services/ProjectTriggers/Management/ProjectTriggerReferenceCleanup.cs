using System.Text.Json;
using System.Text.Json.Nodes;
using Squid.Core.Persistence.Db;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.ProjectTriggers.Exceptions;
using Squid.Message.Models.ProjectTriggers;

namespace Squid.Core.Services.ProjectTriggers.Management;

internal static class ProjectTriggerReferenceCleanup
{
    public static async Task HandleEnvironmentsDeletingAsync(
        IRepository repository,
        IReadOnlyCollection<int> spaceIds,
        IReadOnlyCollection<int> deletingEnvironmentIds,
        bool isRelational,
        CancellationToken ct)
    {
        if (repository == null || spaceIds.Count == 0 || deletingEnvironmentIds.Count == 0) return;

        var deletingSet = deletingEnvironmentIds.ToHashSet();
        var triggers = await repository.Query<ProjectTrigger>(
                t => spaceIds.Contains(t.SpaceId) && !t.IsDeleted
                     && (t.TriggerType == ProjectTriggerTypes.Scheduled || t.TriggerType == ProjectTriggerTypes.DeploymentTarget))
            .OrderBy(t => t.Id)
            .ToListAsync(ct).ConfigureAwait(false);

        var toUpdate = new List<(ProjectTrigger Trigger, string UpdatedJson)>();

        foreach (var trigger in triggers)
        {
            if (string.IsNullOrWhiteSpace(trigger.ConfigurationJson)) continue;

            if (string.Equals(trigger.TriggerType, ProjectTriggerTypes.Scheduled, StringComparison.OrdinalIgnoreCase))
            {
                if (ReferencesAnyScheduledEnvironment(trigger.ConfigurationJson, deletingSet))
                    throw new ProjectTriggerResourceInUseConflictException(
                        "Cannot delete environment because one or more scheduled deployment triggers reference it. Update or delete those triggers first.");
            }
            else if (string.Equals(trigger.TriggerType, ProjectTriggerTypes.DeploymentTarget, StringComparison.OrdinalIgnoreCase))
            {
                var (changed, emptied, updatedJson) = RemoveAutoDeployEnvironments(trigger.ConfigurationJson, deletingSet);
                if (emptied)
                    throw new ProjectTriggerResourceInUseConflictException(
                        "Cannot delete environment because one or more auto-deploy triggers are restricted exclusively to it. Update or delete those triggers first.");

                if (changed)
                    toUpdate.Add((trigger, updatedJson));
            }
        }

        if (toUpdate.Count == 0) return;

        var now = DateTimeOffset.UtcNow;

        foreach (var (trigger, updatedJson) in toUpdate)
        {
            var nextRevision = checked(trigger.Revision + 1);

            if (isRelational)
            {
                await repository.ExecuteUpdateAsync<ProjectTrigger>(
                    t => t.Id == trigger.Id,
                    s => s.SetProperty(t => t.ConfigurationJson, updatedJson)
                        .SetProperty(t => t.Revision, nextRevision)
                        .SetProperty(t => t.ExecutionRevision, nextRevision)
                        .SetProperty(t => t.LastModifiedDate, now),
                    ct).ConfigureAwait(false);
            }
            else
            {
                trigger.ConfigurationJson = updatedJson;
                trigger.Revision = nextRevision;
                trigger.ExecutionRevision = nextRevision;
                trigger.LastModifiedDate = now;
            }
        }
    }

    public static async Task EnsureChannelsNotReferencedAsync(
        IRepository repository,
        IReadOnlyCollection<int> spaceIds,
        IReadOnlyCollection<int> deletingChannelIds,
        CancellationToken ct)
    {
        if (repository == null || spaceIds.Count == 0 || deletingChannelIds.Count == 0) return;

        var deletingSet = deletingChannelIds.ToHashSet();
        var triggers = await repository.QueryNoTracking<ProjectTrigger>(
                t => spaceIds.Contains(t.SpaceId) && !t.IsDeleted)
            .Select(t => t.ConfigurationJson)
            .ToListAsync(ct).ConfigureAwait(false);

        foreach (var json in triggers)
        {
            if (ReferencesAnyChannel(json, deletingSet))
                throw new ProjectTriggerResourceInUseConflictException(
                    "Cannot delete channel because one or more project triggers reference it. Update or delete those triggers first.");
        }
    }

    private static bool ReferencesAnyScheduledEnvironment(string json, HashSet<int> deletingIds)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if ((prop.Name.Equals("sourceEnvironmentId", StringComparison.OrdinalIgnoreCase)
                     || prop.Name.Equals("destinationEnvironmentId", StringComparison.OrdinalIgnoreCase))
                    && prop.Value.ValueKind == JsonValueKind.Number
                    && prop.Value.TryGetInt32(out var id)
                    && deletingIds.Contains(id))
                    return true;
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
    }

    private static (bool Changed, bool Emptied, string UpdatedJson) RemoveAutoDeployEnvironments(string json, HashSet<int> deletingIds)
    {
        try
        {
            var node = JsonNode.Parse(json);
            if (node is not JsonObject obj) return (false, false, null);

            string envKey = null;
            JsonArray envArray = null;

            foreach (var kv in obj)
            {
                if (kv.Key.Equals("environmentIds", StringComparison.OrdinalIgnoreCase) && kv.Value is JsonArray arr)
                {
                    envKey = kv.Key;
                    envArray = arr;
                    break;
                }
            }

            // Empty or omitted environmentIds means "all environments in space" — unaffected.
            if (envArray == null || envArray.Count == 0) return (false, false, null);

            var kept = new List<int>();
            var removedAny = false;

            foreach (var item in envArray)
            {
                if (item != null && item.GetValueKind() == JsonValueKind.Number && item.AsValue().TryGetValue<int>(out var id))
                {
                    if (deletingIds.Contains(id))
                        removedAny = true;
                    else
                        kept.Add(id);
                }
            }

            if (!removedAny) return (false, false, null);
            if (kept.Count == 0) return (false, true, null);

            var nextArray = new JsonArray();
            foreach (var id in kept) nextArray.Add(id);
            obj[envKey] = nextArray;

            return (true, false, obj.ToJsonString());
        }
        catch (JsonException)
        {
            return (false, false, null);
        }
    }

    private static bool ReferencesAnyChannel(string json, HashSet<int> deletingIds)
    {
        if (string.IsNullOrWhiteSpace(json)) return false;

        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;

            foreach (var prop in doc.RootElement.EnumerateObject())
            {
                if (prop.Name.Equals("channelId", StringComparison.OrdinalIgnoreCase)
                    && prop.Value.ValueKind == JsonValueKind.Number
                    && prop.Value.TryGetInt32(out var id)
                    && deletingIds.Contains(id))
                    return true;
            }
        }
        catch (JsonException)
        {
            return false;
        }

        return false;
    }
}
