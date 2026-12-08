using Renci.SshNet;

namespace Squid.Core.Services.DeploymentExecution.Ssh;

public interface ISshConnectionScope : IDisposable
{
    SshClient GetSshClient();
    SftpClient GetSftpClient();

    /// <summary>What the operator should read about the host key: it was learned on first use, or it differs from the one learned earlier (the connection went ahead). Null when there is nothing to say.</summary>
    string HostKeyNotice => null;
}
