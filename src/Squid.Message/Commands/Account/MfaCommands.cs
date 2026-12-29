using System.Text.Json.Serialization;
using Squid.Message.Attributes;
using Squid.Message.Enums;
using Squid.Message.Models.Account;
using Squid.Message.Requests.Account;
using Squid.Message.Response;

namespace Squid.Message.Commands.Account;

[MessageSummary("Complete a forced password change during interactive sign-in using a password-change challenge.")]
[ChangeRisk(ChangeRisk.High)]
[HumanOnly]
[NoIdempotency]
public class CompletePasswordChangeChallengeCommand : ICommand
{
    [SecretField] public string ChallengeToken { get; set; }

    [SecretField] public string NewPassword { get; set; }
}

public class CompletePasswordChangeChallengeResponse : SquidResponse<LoginResponseData>
{
}

[MessageSummary("Start or resume two-factor enrollment during sign-in using an enrollment challenge.")]
[ChangeRisk(ChangeRisk.Low)]
[HumanOnly]
[NoIdempotency]
public class StartMfaEnrollmentCommand : ICommand
{
    [SecretField] public string ChallengeToken { get; set; }

    public string FactorType { get; set; }
}

public class StartMfaEnrollmentResponse : SquidResponse<MfaEnrollmentSetupDto>
{
}

[MessageSummary("Confirm two-factor enrollment during sign-in using an enrollment challenge and verification code.")]
[ChangeRisk(ChangeRisk.High)]
[HumanOnly]
[NoIdempotency]
public class ConfirmMfaEnrollmentCommand : ICommand
{
    [SecretField] public string ChallengeToken { get; set; }

    [SecretField] public string Code { get; set; }
}

public class ConfirmMfaEnrollmentResponse : SquidResponse<MfaEnrollmentConfirmData>
{
}

[MessageSummary("Verify a sign-in second-factor challenge with a verification code or recovery code.")]
[ChangeRisk(ChangeRisk.Medium)]
[HumanOnly]
[NoIdempotency]
public class VerifyMfaChallengeCommand : ICommand
{
    [SecretField] public string ChallengeToken { get; set; }

    [SecretField] public string Code { get; set; }

    [SecretField] public string RecoveryCode { get; set; }
}

public class VerifyMfaChallengeResponse : SquidResponse<LoginResponseData>
{
}

[MessageSummary("Start or resume two-factor enrollment for the currently signed-in user.")]
[ChangeRisk(ChangeRisk.Low)]
[InteractiveSessionOnly]
[HumanOnly]
[NoIdempotency]
public class StartSelfMfaEnrollmentCommand : ICommand
{
    [SecretField] public string CurrentPassword { get; set; }

    public string FactorType { get; set; }
}

public class StartSelfMfaEnrollmentResponse : SquidResponse<MfaEnrollmentSetupDto>
{
}

[MessageSummary("Confirm two-factor enrollment for the currently signed-in user and upgrade the active session.")]
[ChangeRisk(ChangeRisk.High)]
[InteractiveSessionOnly]
[HumanOnly]
[NoIdempotency]
public class ConfirmSelfMfaEnrollmentCommand : ICommand
{
    [SecretField] public string Code { get; set; }
}

public class ConfirmSelfMfaEnrollmentResponse : SquidResponse<MfaEnrollmentConfirmData>
{
}

[MessageSummary("Disable two-factor authentication for the signed-in user when policy allows.")]
[ChangeRisk(ChangeRisk.High)]
[InteractiveSessionOnly]
[HumanOnly]
public class DisableSelfMfaCommand : ICommand
{
    [SecretField] public string CurrentPassword { get; set; }

    [SecretField] public string Code { get; set; }
}

public class DisableSelfMfaResponse : SquidResponse
{
}

[MessageSummary("Rotate one-time two-factor recovery codes for the currently signed-in user.")]
[ChangeRisk(ChangeRisk.High)]
[InteractiveSessionOnly]
[HumanOnly]
[NoIdempotency]
public class RotateMfaRecoveryCodesCommand : ICommand
{
    [SecretField] public string CurrentPassword { get; set; }

    [SecretField] public string Code { get; set; }
}

public class RotateMfaRecoveryCodesResponse : SquidResponse<RotateRecoveryCodesData>
{
}

[RequiresPermission(Permission.UserEdit)]
[SpaceLevelResource("system-level user management outside any space")]
[MessageSummary("Reset two-factor authentication for a target user and revoke their active sessions.")]
[ChangeRisk(ChangeRisk.High)]
[InteractiveSessionOnly]
[HumanOnly]
public class ResetUserMfaCommand : ICommand
{
    [JsonIgnore] public int UserId { get; set; }

    [SecretField] public string OperatorVerificationCode { get; set; }
}

public class ResetUserMfaResponse : SquidResponse
{
}

[MessageSummary("Purge expired MFA authentication challenges and rate-limit buckets.")]
[ChangeRisk(ChangeRisk.Low)]
public class PurgeExpiredMfaRecordsCommand : ICommand
{
}

public class PurgeExpiredMfaRecordsResponse : SquidResponse<int>
{
}
