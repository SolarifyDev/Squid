using Renci.SshNet;

namespace Squid.Core.Services.DeploymentExecution.Ssh;

public interface ISshConnectionScope : IDisposable
{
    SshClient GetSshClient();
    SftpClient GetSftpClient();

    /// <summary>The fingerprint this scope recorded on the target because it had none pinned; null when nothing was learned.</summary>
    string LearnedHostKeyFingerprint => null;
}
