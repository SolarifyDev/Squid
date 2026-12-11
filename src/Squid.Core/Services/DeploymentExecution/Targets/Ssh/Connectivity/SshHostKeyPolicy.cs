namespace Squid.Core.Services.DeploymentExecution.Ssh;

public enum SshHostKeyVerdict
{
    Trusted,
    Mismatch,
    LearnFirstUse
}

/// <summary>
/// The host-key decision table. A fingerprint the target has (configured by the operator, or recorded on first use) must match what
/// the host presents; a target with none yet is learned from its first connection. Pure, so every row is unit-testable.
/// </summary>
public static class SshHostKeyPolicy
{
    public const string Sha256Prefix = "SHA256:";

    /// <summary>Unset is exactly null or empty (as before): a whitespace-only value is a configured pin and never matches.</summary>
    public static SshHostKeyVerdict Decide(string expected, string presented)
    {
        var normalizedPresented = SshConnectionScope.NormalizeFingerprint(presented);

        if (string.IsNullOrEmpty(expected))
            return normalizedPresented.Length == 0 ? SshHostKeyVerdict.Mismatch : SshHostKeyVerdict.LearnFirstUse;

        var matches = string.Equals(normalizedPresented, SshConnectionScope.NormalizeFingerprint(expected), StringComparison.OrdinalIgnoreCase);

        return matches ? SshHostKeyVerdict.Trusted : SshHostKeyVerdict.Mismatch;
    }

    /// <summary>The form recorded on the target: what <c>ssh-keygen -lf</c> prints, so an operator can compare or paste it.</summary>
    public static string ToRecordedForm(string presented) => Sha256Prefix + SshConnectionScope.NormalizeFingerprint(presented);
}
