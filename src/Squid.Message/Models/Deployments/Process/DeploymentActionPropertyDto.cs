using Squid.Message.Attributes;
using Squid.Message.Constants;

namespace Squid.Message.Models.Deployments.Process;

public class DeploymentActionPropertyDto
{
    public int Id { get; set; }

    public int ActionId { get; set; }

    public string PropertyName { get; set; }

    [SecretWhenKey(nameof(PropertyName))]
    [NotLoggedWhenKey(nameof(PropertyName), SpecialVariables.Publishing.AppDockerfile, SpecialVariables.Action.ScriptBody)]
    public string PropertyValue { get; set; }
}
