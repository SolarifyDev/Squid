using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Serilog;

namespace Squid.IntegrationTests.Helpers;

/// <summary>
/// A real OpenSSH <c>sshd</c> run by the current user on a loopback port (no root, no Docker, key auth only), so the SSH transport is
/// exercised against the real daemon: real host key, real SFTP subsystem, real remote shell, real file modes.
/// Needs the <c>sshd</c> and <c>ssh-keygen</c> binaries (every Linux CI runner and macOS dev box has them); <see cref="IsAvailable"/> says
/// whether they were found so a missing one fails loudly instead of letting a test pass without running.
/// </summary>
public sealed class LocalSshd : IDisposable
{
    private static readonly string[] SshdCandidates = { "/usr/sbin/sshd", "/usr/local/sbin/sshd", "/usr/bin/sshd", "/opt/homebrew/sbin/sshd" };

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "squid-sshd-" + Guid.NewGuid().ToString("N")[..10]);
    private Process _process;

    public static string SshdPath => SshdCandidates.FirstOrDefault(File.Exists);

    public static bool IsAvailable => SshdPath != null && (File.Exists("/usr/bin/ssh-keygen") || File.Exists("/usr/local/bin/ssh-keygen"));

    public string Host => "127.0.0.1";
    public int Port { get; private set; }
    public string Username => Environment.UserName;
    public string PrivateKey { get; private set; }
    public string HostKeyFingerprint { get; private set; }

    /// <summary>A scratch directory the remote account can write, for a target's RemoteWorkingDirectory (never the real home).</summary>
    public string RemoteRoot => Path.Combine(_dir, "remote");

    public static LocalSshd Start(string extraConfig = "")
    {
        if (!IsAvailable) throw new InvalidOperationException("sshd / ssh-keygen were not found; the real-sshd tests need OpenSSH installed (apt install openssh-server)");

        var sshd = new LocalSshd();
        sshd.Initialize(extraConfig);

        return sshd;
    }

    private void Initialize(string extraConfig)
    {
        Directory.CreateDirectory(RemoteRoot);

        GenerateKey("rsa", "client", "-m PEM -b 2048");
        PrivateKey = File.ReadAllText(Path.Combine(_dir, "client"));
        File.Copy(Path.Combine(_dir, "client.pub"), Path.Combine(_dir, "authorized_keys"));
        File.SetUnixFileMode(Path.Combine(_dir, "authorized_keys"), UnixFileMode.UserRead | UnixFileMode.UserWrite);

        GenerateKey("ed25519", "hostkey", string.Empty);

        Launch(extraConfig);
    }

    /// <summary>Stops the daemon, gives it a NEW host key and starts it again on the same port: the host now presents a different identity.</summary>
    public void RotateHostKey(string extraConfig = "")
    {
        Stop();

        File.Delete(Path.Combine(_dir, "hostkey"));
        File.Delete(Path.Combine(_dir, "hostkey.pub"));
        GenerateKey("ed25519", "hostkey", string.Empty);

        Launch(extraConfig, Port);
    }

    /// <summary>Restarts the daemon (same host key, same port) with extra sshd_config lines, e.g. to pin one cipher.</summary>
    public void Restart(string extraConfig)
    {
        Stop();
        Launch(extraConfig, Port);
    }

    private void Launch(string extraConfig, int port = 0)
    {
        Port = port == 0 ? FreePort() : port;
        HostKeyFingerprint = ReadFingerprint(Path.Combine(_dir, "hostkey.pub"));

        var arguments = $"-f {Path.Combine(_dir, "sshd_config")}";
        File.WriteAllText(Path.Combine(_dir, "sshd_config"), BuildConfig(extraConfig));
        File.SetUnixFileMode(Path.Combine(_dir, "hostkey"), UnixFileMode.UserRead | UnixFileMode.UserWrite);

        var test = Run(SshdPath, $"-t {arguments}");

        if (test.ExitCode != 0) throw new InvalidOperationException($"sshd rejected its config: {test.Output}");

        _process = Process.Start(new ProcessStartInfo(SshdPath, $"-D -e {arguments}{WithoutPenalties(arguments)}") { RedirectStandardError = true, RedirectStandardOutput = true, UseShellExecute = false });

        WaitUntilListening();
    }

    // OpenSSH 9.8 and later turn an address away for a while ("Not allowed at this time") after connections that did not sign in, and every test comes from the same
    // address. An older sshd has no such option and refuses to start with it.
    private static string WithoutPenalties(string arguments)
    {
        const string option = " -o PerSourcePenalties=no";

        return Run(SshdPath, $"-t {arguments}{option}").ExitCode == 0 ? option : string.Empty;
    }

    // MaxStartups: tests connect at the same time, and by default an sshd turns some of them away once ten have not signed in yet. All three numbers are needed: with one,
    // OpenSSH 10.2 only raises the last and still starts at ten.
    private string BuildConfig(string extraConfig)
    {
        return $"Port {Port}\nListenAddress 127.0.0.1\nHostKey {Path.Combine(_dir, "hostkey")}\nPidFile {Path.Combine(_dir, "sshd.pid")}\n" +
               $"AuthorizedKeysFile {Path.Combine(_dir, "authorized_keys")}\nPasswordAuthentication no\nPubkeyAuthentication yes\nUsePAM no\nStrictModes no\n" +
               "LogLevel ERROR\nMaxStartups 200:30:200\nSubsystem sftp internal-sftp\n" + extraConfig + "\n";
    }

    private void WaitUntilListening()
    {
        for (var i = 0; i < 100; i++)
        {
            try
            {
                using var client = new TcpClient();
                client.Connect(IPAddress.Loopback, Port);
                return;
            }
            catch (SocketException)
            {
                if (_process.HasExited) throw new InvalidOperationException($"sshd exited at startup: {_process.StandardError.ReadToEnd()}");

                Thread.Sleep(100);
            }
        }

        throw new InvalidOperationException($"sshd did not listen on 127.0.0.1:{Port} within 10s");
    }

    private void GenerateKey(string type, string name, string extraArgs)
    {
        var result = Run("ssh-keygen", $"-q -t {type} -N \"\" {extraArgs} -f {Path.Combine(_dir, name)}");

        if (result.ExitCode != 0) throw new InvalidOperationException($"ssh-keygen failed: {result.Output}");
    }

    private static string ReadFingerprint(string publicKeyPath)
    {
        var line = Run("ssh-keygen", $"-lf {publicKeyPath} -E sha256").Output;

        return line.Split(' ', StringSplitOptions.RemoveEmptyEntries).First(p => p.StartsWith("SHA256:", StringComparison.Ordinal));
    }

    private static (int ExitCode, string Output) Run(string file, string args)
    {
        using var process = Process.Start(new ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false });
        var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();

        return (process.ExitCode, output);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private void Stop()
    {
        if (_process == null || _process.HasExited) return;

        _process.Kill();
        _process.WaitForExit();
    }

    public void Dispose()
    {
        Stop();

        try { Directory.Delete(_dir, true); }
        catch (Exception ex) { Log.Debug(ex, "[SshdFixture] Could not remove {Dir}", _dir); }
    }
}
