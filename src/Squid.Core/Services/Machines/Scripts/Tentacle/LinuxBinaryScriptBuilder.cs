namespace Squid.Core.Services.Machines.Scripts.Tentacle;

public sealed class LinuxBinaryScriptBuilder : TentacleInstallScriptBuilderBase
{
    public override string Id => "linux-binary";
    public override string Label => "Binary + systemd";
    public override string OperatingSystem => "Linux";
    public override string InstallationMethod => "Binary";
    public override string ScriptType => "bash";

    protected override string BuildContent(TentacleInstallContext ctx)
    {
        var command = ctx.Command;

        var lines = new List<string>
        {
            "# Step 1: Install Tentacle",
            // This server drives the root-escalation-free sudoers layout, so it says so: --privilege-layout helper skips the installer's own
            // probe of {server}/api/setup/status (an HTTPS request that fails silently against a self-signed server certificate and would leave
            // the host on the legacy layout). --server stays for the installer's other uses of the server address.
            $"curl -fsSL https://raw.githubusercontent.com/SolarifyDev/Squid/main/deploy/scripts/install-tentacle.sh | sudo bash -s -- --server \"{command.ServerUrl}\" --privilege-layout helper",
            "",
            "# Step 2: Register with server"
        };

        // `sudo` is required: without it register runs as the invoking user and
        // persists its config to ~/.config/squid-tentacle/... — unreachable by
        // the dedicated `squid-tentacle` service user the systemd unit will run
        // as in Step 3. With sudo the config lands in /etc/squid-tentacle/...
        // and the post-register chown (InstanceOwnershipHandover) hands those
        // files to the service user so startup doesn't hit PermissionDenied.
        var registerArgs = new List<string>
        {
            "sudo squid-tentacle register",
            $"--server \"{command.ServerUrl}\"",
            $"--api-key \"{ctx.ApiKey}\"",
            "--flavor Tentacle"
        };

        if (!string.IsNullOrWhiteSpace(ctx.RolesCsv))
            registerArgs.Add($"--role \"{ctx.RolesCsv}\"");

        if (!string.IsNullOrWhiteSpace(ctx.EnvironmentsCsv))
            registerArgs.Add($"--environment \"{ctx.EnvironmentsCsv}\"");

        if (!string.IsNullOrWhiteSpace(command.MachineName))
            registerArgs.Add($"--name \"{command.MachineName}\"");

        if (ctx.IsListening)
        {
            registerArgs.Add($"--listening-host \"{command.ListeningHostName}\"");
            registerArgs.Add($"--listening-port \"{command.ListeningPort}\"");
        }
        else
        {
            registerArgs.Add($"--comms-url \"{command.ServerCommsUrl}\"");
        }

        // Server TLS thumbprint pinning applies to BOTH modes. Listening: the Tentacle's
        // initial HTTP register-with call verifies the Server's cert. Polling: every
        // Halibut poll connection verifies it on every handshake. Without --server-cert
        // ServerCertificateValidator falls into backward-compat "accept with warning"
        // — works but unsafe.
        if (!string.IsNullOrWhiteSpace(ctx.ServerThumbprint))
            registerArgs.Add($"--server-cert \"{ctx.ServerThumbprint}\"");

        lines.Add(JoinLines(registerArgs.ToArray()));
        lines.Add("");
        lines.Add("# Step 3: Install as systemd service");
        lines.Add("sudo squid-tentacle service install");

        return string.Join("\n", lines);
    }
}
