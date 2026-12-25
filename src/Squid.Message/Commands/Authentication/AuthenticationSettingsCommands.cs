using System.Text.Json.Serialization;
using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Account;
using Squid.Message.Response;

namespace Squid.Message.Commands.Authentication;

[RequiresPermission(Permission.AdministerSystem)]
[SpaceLevelResource("system-level administration outside any project or environment")]
[MessageSummary("Update instance-wide authentication and two-factor enforcement settings.")]
[ChangeRisk(ChangeRisk.High)]
[InteractiveSessionOnly]
[HumanOnly]
public class UpdateAuthenticationSettingsCommand : ICommand
{
    [JsonRequired] public bool RequireTwoFactor { get; set; }

    [SecretField] public string OperatorVerificationCode { get; set; }
}

public class UpdateAuthenticationSettingsResponse : SquidResponse<AuthenticationSettingsDto>
{
}
