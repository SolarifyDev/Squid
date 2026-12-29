using Squid.Message.Enums.Events;

namespace Squid.Message.Constants.Events;

/// <summary>
/// Single source of truth mapping each <see cref="EventCategory"/> to its
/// operator-facing display name + message template. The template carries
/// <c>{Placeholder}</c> tokens (Project / Release / Environment / Document) that
/// the UI renders + linkifies against the event's structured References — so the
/// fat English text is NOT duplicated into every persisted row.
///
/// <para>Every <see cref="EventCategory"/> MUST have a descriptor here; a drift
/// test pins that (see EventCategoryRegistryTests).</para>
/// </summary>
public static class EventCategoryRegistry
{
    public sealed record Descriptor(string DisplayName, string MessageTemplate);

    private static readonly IReadOnlyDictionary<EventCategory, Descriptor> Descriptors = new Dictionary<EventCategory, Descriptor>
    {
        [EventCategory.DocumentCreated] = new("Document created", "{Document} was created"),
        [EventCategory.DocumentModified] = new("Document modified", "{Document} was modified"),
        [EventCategory.DocumentDeleted] = new("Document deleted", "{Document} was deleted"),

        [EventCategory.DeploymentQueued] = new("Deployment queued", "Deployed {Release} to {Environment}"),
        [EventCategory.DeploymentStarted] = new("Deployment started", "Deploy to {Environment} started for {Release}"),
        [EventCategory.ManualInterventionRaised] = new("Manual intervention interruption raised", "Deploy to {Environment} requires manual intervention for {Release}"),
        [EventCategory.ManualInterventionSubmitted] = new("Manual intervention submitted", "Manual intervention submitted for deploy to {Environment} for {Release}"),
        [EventCategory.GuidedFailureRaised] = new("Guided failure interruption raised", "Deploy to {Environment} hit a guided failure for {Release}"),
        [EventCategory.DeploymentResumed] = new("Deployment resumed", "Deploy to {Environment} resumed for {Release}"),
        [EventCategory.DeploymentSucceeded] = new("Deployment succeeded", "Deploy to {Environment} succeeded for {Release}"),
        [EventCategory.DeploymentFailed] = new("Deployment failed", "Deploy to {Environment} failed for {Release}"),
        [EventCategory.DeploymentCanceled] = new("Deployment canceled", "Deploy to {Environment} canceled for {Release}"),
        [EventCategory.DeploymentTimedOut] = new("Deployment timed out", "Deploy to {Environment} timed out for {Release}"),

        [EventCategory.EnvironmentProtectionChanged] = new("Environment protection changed", "Protection of {Document} was changed"),
        [EventCategory.AgentPlanApplied] = new("Plan applied", "A previewed plan was applied"),
        [EventCategory.SpaceAgentPolicyChanged] = new("AI agent policy changed", "What AI agents may do in the space was changed"),
        [EventCategory.TargetEnrollmentTicketIssued] = new("Enrollment ticket issued", "A one-time ticket to enroll a new target was issued"),
        [EventCategory.TargetEnrolled] = new("Target enrolled", "A new target was enrolled with a one-time ticket"),
        [EventCategory.TargetReEnrolled] = new("Target re-enrolled", "A target registered again with its enrollment ticket and a new certificate"),
        [EventCategory.TargetEnrollmentTicketRevoked] = new("Enrollment ticket revoked", "An enrollment ticket was revoked: its target can no longer register with it"),
        [EventCategory.SecretKeptForPerson] = new("Secret kept for a person", "A value an AI agent's call made was kept for its person to view once: {Document}"),
        [EventCategory.SecretRevealedToPerson] = new("Secret shown to a person", "A value kept for a person was shown to them once: {Document}"),

        [EventCategory.TwoFactorPolicyChanged] = new("Two-factor authentication policy changed", "Instance two-factor authentication policy was changed"),
        [EventCategory.UserTwoFactorEnrolled] = new("Two-factor authentication enabled", "Two-factor authentication was enabled for {Document}"),
        [EventCategory.UserTwoFactorDisabled] = new("Two-factor authentication disabled", "Two-factor authentication was disabled for {Document}"),
        [EventCategory.UserTwoFactorReset] = new("Two-factor authentication reset", "Two-factor authentication was reset for {Document}"),
        [EventCategory.UserRecoveryCodesRotated] = new("Recovery codes rotated", "Two-factor recovery codes were rotated for {Document}"),
        [EventCategory.UserRecoveryCodeUsed] = new("Recovery code used", "A two-factor recovery code was used for {Document}"),
        [EventCategory.UserTwoFactorRateLimited] = new("Two-factor authentication rate limited", "Two-factor authentication was temporarily blocked for {Document} after repeated failed attempts"),

        [EventCategory.ImportedOctopusEvent] = new("Imported Octopus event", "Octopus event imported for {Release} to {Environment}")
    };

    public static Descriptor Describe(EventCategory category) =>
        Descriptors.TryGetValue(category, out var descriptor)
            ? descriptor
            : throw new ArgumentOutOfRangeException(nameof(category), category, "No registry descriptor for this event category");

    public static bool Has(EventCategory category) => Descriptors.ContainsKey(category);
}
