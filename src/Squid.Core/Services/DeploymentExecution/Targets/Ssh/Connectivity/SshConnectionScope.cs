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

    private string _pinnedFingerprint;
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

    public string LearnedHostKeyFingerprint { get; private set; }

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
        var expected = string.IsNullOrEmpty(_expectedFingerprint) ? _pinnedFingerprint : _expectedFingerprint;
        var verdict = SshHostKeyPolicy.Decide(expected, presented);

        if (verdict == SshHostKeyVerdict.LearnFirstUse)
            (verdict, expected) = LearnFirstUse(presented);

        if (verdict == SshHostKeyVerdict.Trusted) return true;

        Log.Warning("[SSH] Host fingerprint mismatch for {Host}: expected={Expected}, actual={Actual}", _connectionInfo.Host, expected, presented);
        _hostKeyRejection = (expected, SshHostKeyPolicy.ToRecordedForm(presented));

        return false;
    }

    // First connection to a target that pins nothing yet: trust what it presents and record it, unless a concurrent connection
    // recorded a different key first, in which case this one is checked against that.
    private (SshHostKeyVerdict Verdict, string Expected) LearnFirstUse(string presented)
    {
        if (_hostKeyStore == null || _machineId <= 0)
        {
            Log.Warning("[SSH] No host key is pinned for {Host}:{Port} and it cannot be recorded (not a saved target); accepting {Fingerprint} unverified", _connectionInfo.Host, _connectionInfo.Port, presented);
            return (SshHostKeyVerdict.Trusted, null);
        }

        var recorded = SshHostKeyPolicy.ToRecordedForm(presented);
        var result = LearnOnStore(recorded);

        if (result == null || string.IsNullOrEmpty(result.Fingerprint)) return (SshHostKeyVerdict.Trusted, null);

        _pinnedFingerprint = result.Fingerprint;

        if (result.Written) AnnounceLearned(recorded);

        return (SshHostKeyPolicy.Decide(result.Fingerprint, presented), result.Fingerprint);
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
        LearnedHostKeyFingerprint = recorded;

        Log.Warning("[SSH] Host {Host}:{Port} had no pinned host key; trusted {Fingerprint} on first use and recorded it on machine {MachineId}. Later connections must present the same key", _connectionInfo.Host, _connectionInfo.Port, recorded, _machineId);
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
