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

    /// <summary>
    /// Interactive user IDs that are always required to use 2FA even when <see cref="RequireTwoFactor"/> is <c>false</c>.
    /// Leave <c>null</c> to keep the current list unchanged; pass an empty array to clear it.
    /// </summary>
    public List<int> IncludedUserIds { get; set; }

    /// <summary>
    /// Interactive user IDs that are always exempted from forced 2FA even when <see cref="RequireTwoFactor"/> is <c>true</c>.
    /// Leave <c>null</c> to keep the current list unchanged; pass an empty array to clear it.
    /// </summary>
    public List<int> ExcludedUserIds { get; set; }

    /// <summary>
    /// Optional policy version captured when the caller loaded settings. When supplied, the update fails with
    /// HTTP 409 (<c>AuthenticationSettingsConcurrentChange</c>) if another administrator has already changed the policy.
    /// </summary>
    public long? ExpectedPolicyVersion { get; set; }

    [SecretField] public string OperatorVerificationCode { get; set; }
}

public class UpdateAuthenticationSettingsResponse : SquidResponse<AuthenticationSettingsDto>
{
}
