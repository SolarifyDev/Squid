using Squid.Message.Enums.Apps;

namespace Squid.Core.Persistence.Entities.Apps;

/// <summary>A publish of an app that goes on without the page that started it. Read with EF; every write goes through <c>IAppSetupStore</c>, because it depends on who holds the run.</summary>
public class AppSetupRun : IEntity<int>
{
    public int Id { get; set; }

    public int SpaceId { get; set; }

    // Who started it, and with what: the run acts as them, for as long as it stands.
    public int UserId { get; set; }
    public int? ApiKeyId { get; set; }
    public int? SignInVersion { get; set; }

    // What to publish
    public int? ProjectId { get; set; }
    public string Name { get; set; }
    public int? MachineId { get; set; }
    public string PackageId { get; set; }
    public string Version { get; set; }
    public string PackageSha256 { get; set; }
    public string Source { get; set; }
    public int? ContainerPort { get; set; }
    public string HealthPath { get; set; }
    public bool WithoutPackageScripts { get; set; }

    // Null: those the app has.
    public string Parts { get; set; }

    public string Steps { get; set; }
    public string StepsSha256 { get; set; }

    // Whoever started it asked for the image to be built anew: one value for all of its publishes, so that they build once. Null: nobody asked.
    public Guid? BuildAgainRequest { get; set; }

    // Known also once the variables themselves are gone. Null: from before this was recorded.
    public bool? HadVariables { get; set; }

    // The version it was started with, once Version is a copy of it. A run makes one copy at most.
    public string CopiedFrom { get; set; }

    // The newest project and deployment when the person started it: what is newer was made by this run or by somebody else meanwhile.
    public int SeenProjectId { get; set; }
    public int SeenDeploymentId { get; set; }

    // What was approved with it: publishes of this same file to the same place. Null: one.
    public int? MaxPublishes { get; set; }
    public DateTimeOffset? ApprovedUntil { get; set; }

    public AppSetupStatus Status { get; set; }
    public AppSetupStep Step { get; set; }
    public string WaitingFor { get; set; }

    public int Claim { get; set; }
    public int Failures { get; set; }
    public string LeaseOwner { get; set; }
    public DateTimeOffset? LeaseUntil { get; set; }

    // Of the last publish while the run goes on after a repair; of the run once it is over.
    public string ResultCode { get; set; }
    public string ResultDetail { get; set; }

    // Why publishing refused it, and the field of the request that was about. Null when it ended otherwise.
    public string ResultReason { get; set; }
    public string ResultField { get; set; }

    public DateTimeOffset CreatedDate { get; set; }
    public DateTimeOffset? FinishedDate { get; set; }
}
