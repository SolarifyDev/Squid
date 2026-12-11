using Squid.Message.Attributes;

namespace Squid.Message.Models.Deployments.Process;

public class ActionPropertyModel
{
    public string PropertyName { get; set; }

    [SecretWhenKey(nameof(PropertyName))]
    public string PropertyValue { get; set; }
}
