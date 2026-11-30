namespace Squid.Message.Models.Deployments.Runbook;

public class RunbookRunStatusDto : RunbookRunDto
{
    public DateTimeOffset? StartTime { get; set; }

    public DateTimeOffset? CompletedTime { get; set; }

    public string ErrorMessage { get; set; }
}
