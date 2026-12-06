using Renci.SshNet;
using Renci.SshNet.Common;
using Serilog;

namespace Squid.Core.Services.DeploymentExecution.Ssh;

public class SshConnectionScope : ISshConnectionScope
{
    private readonly Renci.SshNet.ConnectionInfo _connectionInfo;
    private readonly string _expectedFingerprint;
    private readonly ISshHostKeyStore _hostKeyStore;
    private readonly int _machineId;

    private SshHostKeyLearnResult _learned;
    private (string Expected, string Presented)? _hostKeyRejection;

    private static readonly TimeSpan KeepAliveInterval = TimeSpan.FromSeconds(30);

    private SshClient _sshClient;
    private SftpClient _sftpClient;
    private readonly object _lock = new();

    internal SshConnectionScope(Renci.SshNet.ConnectionInfo connectionInfo, string expectedFingerprint) : this(connectionInfo, expectedFingerprint, null, 0)
    {
    }

    internal SshConnectionScope(Renci.SshNet.ConnectionInfo connectionInfo, string expectedFingerprint, ISshHostKeyStore hostKeyStore, int machineId)
    {
        _connectionInfo = connectionInfo;
        _expectedFingerprint = expectedFingerprint;
        _hostKeyStore = hostKeyStore;
        _machineId = machineId;
    }

    public string HostKeyNotice { get; private set; }

    public SshClient GetSshClient()
    {
        if (_sshClient != null) return _sshClient;

        lock (_lock)
        {
            if (_sshClient != null) return _sshClient;

            var client = new SshClient(_connectionInfo);
            client.KeepAliveInterval = KeepAliveInterval;
            client.ErrorOccurred += OnClientError;
            AttachFingerprintValidation(client);
            ConnectClient(client);

            Log.Information("[SSH] SSH client connected to {Host}:{Port}", _connectionInfo.Host, _connectionInfo.Port);

            _sshClient = client;
            return _sshClient;
        }
    }

    public SftpClient GetSftpClient()
    {
        if (_sftpClient != null) return _sftpClient;

        lock (_lock)
        {
            if (_sftpClient != null) return _sftpClient;

            var client = new SftpClient(_connectionInfo);
            client.KeepAliveInterval = KeepAliveInterval;
            client.ErrorOccurred += OnClientError;
            AttachFingerprintValidation(client);
            ConnectClient(client);

            Log.Information("[SSH] SFTP client connected to {Host}:{Port}", _connectionInfo.Host, _connectionInfo.Port);

            _sftpClient = client;
            return _sftpClient;
        }
    }

    private void AttachFingerprintValidation(BaseClient client)
    {
        client.HostKeyReceived += (_, e) => e.CanTrust = IsHostKeyTrusted(e.FingerPrintSHA256);
    }

    // SSH.NET reports a refused host key only as "Key exchange negotiation failed"; surface why instead.
    private void ConnectClient(BaseClient client)
    {
        try
        {
            client.Connect();
        }
        catch (SshConnectionException) when (_hostKeyRejection.HasValue)
        {
            throw new SshHostKeyMismatchException(_connectionInfo.Host, _connectionInfo.Port, _hostKeyRejection.Value.Expected, _hostKeyRejection.Value.Presented);
        }

        LogNegotiatedAlgorithms();
    }

    internal bool IsHostKeyTrusted(string presented)
    {
        var expected = _expectedFingerprint;
        var verdict = SshHostKeyPolicy.Decide(expected, presented);

        if (verdict == SshHostKeyVerdict.LearnFirstUse)
            (verdict, expected) = CheckLearned(presented);

        if (verdict == SshHostKeyVerdict.Trusted) return true;

        Log.Warning("[SSH] Host fingerprint mismatch for {Host}: expected={Expected}, actual={Actual}", _connectionInfo.Host, expected, presented);
        _hostKeyRejection = (expected, SshHostKeyPolicy.ToRecordedForm(presented));

        return false;
    }

    // The operator set no fingerprint: the key is learned from the first connection and a later change is reported WITHOUT refusing
    // (a rebuilt host or a load-balanced pool keeps deploying). Only a fingerprint the operator typed is strict.
    private (SshHostKeyVerdict Verdict, string Expected) CheckLearned(string presented)
    {
        if (_hostKeyStore == null || _machineId <= 0)
        {
            Log.Warning("[SSH] No host key is pinned for {Host}:{Port} and it cannot be recorded (not a saved target); accepting {Fingerprint} unverified", _connectionInfo.Host, _connectionInfo.Port, presented);
            return (SshHostKeyVerdict.Trusted, null);
        }

        var recorded = SshHostKeyPolicy.ToRecordedForm(presented);
        var learned = _learned ?? LearnOnStore(recorded);

        if (learned == null || string.IsNullOrEmpty(learned.Fingerprint)) return (SshHostKeyVerdict.Trusted, null);

        _learned = learned with { Written = false };

        if (learned.Configured) return (SshHostKeyPolicy.Decide(learned.Fingerprint, presented), learned.Fingerprint);

        if (learned.Written) AnnounceLearned(recorded);
        else if (SshHostKeyPolicy.Decide(learned.Fingerprint, presented) != SshHostKeyVerdict.Trusted) WarnChanged(learned.Fingerprint, recorded);

        return (SshHostKeyVerdict.Trusted, learned.Fingerprint);
    }

    private SshHostKeyLearnResult LearnOnStore(string recorded)
    {
        try
        {
            return Task.Run(() => _hostKeyStore.LearnAsync(_machineId, recorded, CancellationToken.None)).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[SSH] Could not record the host key of {Host}:{Port} on machine {MachineId}; accepting it unverified this time", _connectionInfo.Host, _connectionInfo.Port, _machineId);
            return null;
        }
    }

    private void AnnounceLearned(string recorded)
    {
        HostKeyNotice = $"No host key fingerprint is set on this target: trusted {recorded} on first use and remembered it. Later changes are reported but do not stop the connection; to enforce, set the fingerprint on the target.";

        Log.Warning("[SSH] Host {Host}:{Port} had no pinned host key; trusted {Fingerprint} on first use and recorded it on machine {MachineId}", _connectionInfo.Host, _connectionInfo.Port, recorded, _machineId);
    }

    private void WarnChanged(string learned, string presented)
    {
        HostKeyNotice ??= $"WARNING: the SSH host key of {_connectionInfo.Host}:{_connectionInfo.Port} changed: learned {learned}, presented {presented}. Continuing because no fingerprint is set on the target. If this host was rebuilt, clear the target's fingerprint to re-learn; to enforce, set the fingerprint on the target.";

        Log.Warning("[SSH] Host key of {Host}:{Port} on machine {MachineId} changed: learned={Learned}, presented={Presented}; continuing because no fingerprint is configured", _connectionInfo.Host, _connectionInfo.Port, _machineId, learned, presented);
    }

    private void LogNegotiatedAlgorithms()
    {
        Log.Debug("[SSH] Negotiated with {Host}:{Port}: kex={Kex}, hostKey={HostKey}, cipher={Cipher}, mac={Mac}", _connectionInfo.Host, _connectionInfo.Port, _connectionInfo.CurrentKeyExchangeAlgorithm, _connectionInfo.CurrentHostKeyAlgorithm, _connectionInfo.CurrentServerEncryption, _connectionInfo.CurrentServerHmacAlgorithm);
    }

    internal static string NormalizeFingerprint(string fingerprint)
    {
        if (string.IsNullOrEmpty(fingerprint)) return string.Empty;

        var normalized = fingerprint.Trim();

        if (normalized.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase))
            normalized = normalized.Substring(7);

        if (normalized.StartsWith("MD5:", StringComparison.OrdinalIgnoreCase))
            normalized = normalized.Substring(4);

        return normalized.Replace(":", string.Empty).Replace("-", string.Empty);
    }

    private void OnClientError(object sender, ExceptionEventArgs e)
    {
        Log.Error(e.Exception, "[SSH] Client error on {Host}:{Port}", _connectionInfo.Host, _connectionInfo.Port);
    }

    public void Dispose()
    {
        if (_sftpClient != null)
        {
            if (_sftpClient.IsConnected) _sftpClient.Disconnect();
            _sftpClient.Dispose();
        }

        if (_sshClient != null)
        {
            if (_sshClient.IsConnected) _sshClient.Disconnect();
            _sshClient.Dispose();
        }
    }
}
