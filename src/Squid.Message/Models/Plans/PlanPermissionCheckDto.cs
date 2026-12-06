namespace Squid.Message.Models.Plans;

/// <summary>One permission an operation's message requires, and whether the caller holds it over the operation's targets.</summary>
public class PlanPermissionCheckDto
{
    public string Permission { get; set; }

    public bool Granted { get; set; }
}
