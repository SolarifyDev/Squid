namespace Squid.Message.Models.Deployments.Runbook;

public class RunbookRunStatusDto : RunbookRunDto
{
    public string EnvironmentName { get; set; }

    public DateTimeOffset? StartTime { get; set; }

    public DateTimeOffset? CompletedTime { get; set; }

    public string ErrorMessage { get; set; }
}
