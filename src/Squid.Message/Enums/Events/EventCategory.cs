namespace Squid.Message.Enums.Events;

/// <summary>
/// The kind of audited event. Stored as <c>smallint</c> (the enum is
/// <c>short</c>-backed) to keep the high-volume <c>event</c> table lean.
///
/// <para>Values are explicit and MUST NOT be renumbered — they are persisted.
/// Numbering is grouped (1-9 document audit, 10+ deployment lifecycle) with
/// gaps left for future additions within each group.</para>
/// </summary>
public enum EventCategory : short
{
    // ── Document audit (generic — any persisted entity) ──────────────────────
    DocumentCreated = 1,
    DocumentModified = 2,
    DocumentDeleted = 3,

    // ── Deployment lifecycle ─────────────────────────────────────────────────
    DeploymentQueued = 10,
    DeploymentStarted = 11,
    ManualInterventionRaised = 12,
    ManualInterventionSubmitted = 13,
    GuidedFailureRaised = 14,
    DeploymentResumed = 15,
    DeploymentSucceeded = 16,
    DeploymentFailed = 17,
    DeploymentCanceled = 18,
    DeploymentTimedOut = 19,

    // ── AI agent governance ──────────────────────────────────────────────────
    // 20-23 are kept for the approval events of planned AI agent changes.
    EnvironmentProtectionChanged = 24,
    AgentPlanApplied = 25,
    SpaceAgentPolicyChanged = 26,
    TargetEnrollmentTicketIssued = 27,
    TargetEnrolled = 28,
    TargetReEnrolled = 29,
    TargetEnrollmentTicketRevoked = 30,
    // A value an AI agent's call produced (a new API key) was kept for its person to view once, and when they viewed it.
    SecretKeptForPerson = 31,
    SecretRevealedToPerson = 32,

    // ── Authentication & MFA ─────────────────────────────────────────────────
    TwoFactorPolicyChanged = 40,
    UserTwoFactorEnrolled = 41,
    UserTwoFactorDisabled = 42,
    UserTwoFactorReset = 43,
    UserRecoveryCodesRotated = 44,
    UserRecoveryCodeUsed = 45,
    UserTwoFactorRateLimited = 46,

    // ── Imported history ─────────────────────────────────────────────────────
    // An Octopus event with no matching Squid category; its original Octopus
    // category and message are kept in references_json.Octopus.
    ImportedOctopusEvent = 100
}
