using System.Globalization;
using Squid.Core.Persistence.Entities.Deployments;
using Squid.Core.Services.DeploymentExecution.Filtering;
using Squid.Core.Services.Machines;
using Squid.Core.Services.Packages.BuiltIn;
using Squid.Core.Services.Publishing;
using Squid.Core.Services.Publishing.Outcomes;
using Squid.Core.Services.Publishing.Recipes.Kubernetes;
using Squid.Core.Services.Deployments.ServerTask;
using Squid.Message.Enums;
using Squid.Message.Models.Apps;
using Squid.Message.Models.Publishing;
using ProjectEntity = Squid.Core.Persistence.Entities.Deployments.Project;

namespace Squid.Core.Services.Apps;

/// <summary>What the Apps pages say about an app, worked out from its publishes, servers and settings. No reads, no state.</summary>
public static class AppProjection
{
    /// <summary>Everything known about one app: its <see cref="LatestOf">latest</see> publish, the one that succeeded last in the same environment, the machines of the space the caller sees, and its settings there.</summary>
    public sealed record AppFacts(ProjectEntity Project, AppPublish Latest, AppPublish Online, IReadOnlyDictionary<int, Machine> Machines, IReadOnlyList<AppInputValue> Inputs);

    public static T Describe<T>(AppFacts facts) where T : AppDto, new()
    {
        var marker = PublishedProjectMarker.TryParse(facts.Project.Json);
        var servers = ServersOf(facts);
        var problem = ProblemOf(facts, servers);
        if (problem != null) problem.Help = PublishHelp.For(problem.Code);

        return new T
        {
            ProjectId = facts.Project.Id,
            Name = facts.Project.Name,
            Slug = facts.Project.Slug,
            Kind = marker.Recipe,
            PackageId = marker.PackageId,
            CanPublish = marker.Recipe != KubernetesContainersRecipe.RecipeKind,
            Status = StatusOf(facts, problem),
            Problem = problem,
            Address = AddressOf(facts, servers),
            Version = facts.Online?.Version,
            Servers = servers.Select(s => new AppServerRefDto { Id = s.Id, Name = s.Name }).ToList(),
            UpdatedAt = facts.Latest?.At,
            EnvironmentId = facts.Latest?.EnvironmentId
        };
    }

    /// <summary>The publish an app is described by: the newest that is still to end, and else the one that ran last. An older one that waits behind a newer means the app is not settled yet.</summary>
    public static AppPublish LatestOf(IEnumerable<AppPublish> publishes)
    {
        var all = publishes.ToList();

        return all.Where(p => p.IsUnfinished).MaxBy(p => p.DeploymentId) ?? LastRunOf(all);
    }

    /// <summary>By the rule of <see cref="PublishOrder"/>.</summary>
    public static AppPublish LastRunOf(IEnumerable<AppPublish> publishes) => publishes.MaxBy(p => (PublishOrder.RanAtOf(p.At, p.StartedAt), p.DeploymentId));

    public static AppStatus StatusOf(AppFacts facts, AppProblemDto problem)
    {
        if (IsRunning(facts.Latest)) return AppStatus.Publishing;
        if (facts.Online == null) return AppStatus.NotOnline;

        return problem == null ? AppStatus.Online : AppStatus.NeedsAttention;
    }

    /// <summary>Why this publish did not work; null when it did or is still going. What the script reported wins over the bare state of the task.</summary>
    public static AppProblemDto ProblemOf(AppPublish publish)
    {
        if (publish == null || publish.State == TaskState.Success || IsRunning(publish)) return null;

        var failure = PublishOutcomeJson.Read(publish.TaskJson).FirstOrDefault(o => o.FailureCode != null);

        return new AppProblemDto { Code = CodeOf(publish.State, failure), Detail = failure?.FailureDetail, Version = publish.Version };
    }

    /// <summary>What may be said about where a stored version came from; null when nothing is known about the file it has now.</summary>
    public static AppVersionOriginDto OriginOf(AppReleasePackage package)
    {
        if (package == null || PackageOrigins.Read(package.Origin, package.Sha256) is not { } origin) return null;

        return new AppVersionOriginDto { Kind = origin.Kind, UploadedBy = package.UploadedBy, Repository = origin.Repository, Reference = origin.Reference, Folder = origin.Folder, Commit = origin.Commit };
    }

    /// <summary>The app's own setting for the environment; null when nothing was given and its package's own applies.</summary>
    public static string InputOf(AppFacts facts, string name)
    {
        var environmentId = facts.Latest?.EnvironmentId.ToString(CultureInfo.InvariantCulture);
        var value = facts.Inputs.FirstOrDefault(i => i.EnvironmentId == environmentId && i.Name == PlanInputVariables.Name(name))?.Value;

        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static bool IsRunning(AppPublish publish) => publish?.IsUnfinished == true;

    private static string CodeOf(string state, PublishOutcome failure) => state switch
    {
        TaskState.Paused => AppProblemCodes.Waiting,
        TaskState.Cancelled => failure?.FailureCode == AppSetupResultCodes.Superseded ? AppSetupResultCodes.Superseded : AppProblemCodes.Cancelled,
        TaskState.TimedOut => AppProblemCodes.TimedOut,
        _ => failure?.FailureCode ?? PublishFailureCodes.Unknown
    };

    private static AppProblemDto ProblemOf(AppFacts facts, IReadOnlyList<Machine> servers)
    {
        if (ProblemOf(facts.Latest) is { } failed) return failed;

        var unreachable = facts.Online != null && servers.Any(s => s.HealthStatus == MachineHealthStatus.Unavailable);

        return unreachable ? new AppProblemDto { Code = AppProblemCodes.ServerUnreachable } : null;
    }

    /// <summary>Whether the caller sees every server the app is placed on. When not, a rollback naming the servers they see would reach the wrong ones.</summary>
    public static bool SeesEveryServer(AppFacts facts) => PlacedOn(facts).All(facts.Machines.ContainsKey);

    private static HashSet<int> PlacedOn(AppFacts facts) => DeploymentTargetFinder.ParseTargetSelection((facts.Online ?? facts.Latest)?.DeploymentJson).SpecificMachineIds;

    private static List<Machine> ServersOf(AppFacts facts)
    {
        return PlacedOn(facts).Order().Where(facts.Machines.ContainsKey).Select(id => facts.Machines[id]).ToList();
    }

    // The port the script reported; an app published before scripts reported it has the port it was given. The host is the one Squid reaches the server at, which for a server
    // that calls Squid is not known, so there it is the address the server sees itself at.
    private static string AddressOf(AppFacts facts, IReadOnlyList<Machine> servers)
    {
        if (facts.Online == null || servers.Count != 1) return null;

        var outcome = PublishOutcomeJson.Read(facts.Online.TaskJson).FirstOrDefault(o => o.MachineId == servers[0].Id);
        var host = HostOf(servers[0].Endpoint) ?? outcome?.Host;
        var port = outcome?.Port ?? GivenPort(facts);

        if (string.IsNullOrEmpty(host) || port == null) return null;

        return $"http://{(host.Contains(':') ? $"[{host}]" : host)}:{port}";
    }

    private static int? GivenPort(AppFacts facts) => int.TryParse(InputOf(facts, PlanInputNames.HostPort), NumberStyles.None, CultureInfo.InvariantCulture, out var port) ? port : null;

    private static string HostOf(string endpoint)
    {
        var host = EndpointJsonHelper.GetField(endpoint, "Host");

        if (!string.IsNullOrWhiteSpace(host)) return host.Trim('[', ']', ' ');

        return Uri.TryCreate(EndpointJsonHelper.GetField(endpoint, "Uri"), UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri.Host.Trim('[', ']') : null;
    }
}
