namespace Squid.Core.Services.DeploymentExecution.Ssh;

/// <summary>The host presented a key other than the one pinned for the target (configured, or recorded on first use).</summary>
public sealed class SshHostKeyMismatchException : InvalidOperationException
{
    public string Host { get; }
    public int Port { get; }
    public string ExpectedFingerprint { get; }
    public string PresentedFingerprint { get; }

    public SshHostKeyMismatchException(string host, int port, string expectedFingerprint, string presentedFingerprint) : base(BuildMessage(host, port, expectedFingerprint, presentedFingerprint))
    {
        Host = host;
        Port = port;
        ExpectedFingerprint = expectedFingerprint;
        PresentedFingerprint = presentedFingerprint;
    }

    internal static string BuildMessage(string host, int port, string expected, string presented)
    {
        return $"SSH host key mismatch for {host}:{port}: the target is pinned to {expected} but the host presented {presented}. " +
               "No credentials or script were sent. If the host key legitimately changed (reinstall, key rotation), edit the target and set its fingerprint to the new value, " +
               "or clear it so the next connection records the key it presents; otherwise treat this as a possible man-in-the-middle attack.";
    }
}
