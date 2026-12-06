using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Squid.Calamari.Host;

namespace Squid.Calamari.Tests.Calamari.Host;

/// <summary>
/// A server-local Calamari run delivers the sensitive-variable password in the environment, not on argv (argv is readable by every other script on the server through
/// /proc/&lt;pid&gt;/cmdline). run-script and deploy-package already read it from there; apply-yaml must too. Tier: real squid-calamari process, real encrypted file, fake kubectl.
/// </summary>
public sealed class ApplyYamlSensitivePasswordEnvVarTests
{
    private const string Password = "env-only-password";
    private const string SecretValue = "s3cr3t-from-env-decrypt";

    [Fact]
    public void AllCommands_ReadTheSameEnvironmentVariableName()
    {
        RunScriptCliCommandHandler.SensitivePasswordEnvVar.ShouldBe("SQUID_CALAMARI_SENSITIVE_PASSWORD");
        DeployPackageCliCommandHandler.SensitivePasswordEnvVar.ShouldBe("SQUID_CALAMARI_SENSITIVE_PASSWORD");
    }

    [Fact]
    public async Task ApplyYaml_PasswordOnlyInEnvironment_DecryptsSensitiveVariables()
    {
        if (OperatingSystem.IsWindows()) return;

        using var dir = new TempDir();

        // Exactly what a server-local template renders: an empty --password= on argv and the real one in the environment.
        var output = await RunApplyYamlAsync(dir, "--password=", Password);

        output.ShouldContain(SecretValue, customMessage: "apply-yaml must read SQUID_CALAMARI_SENSITIVE_PASSWORD; otherwise the sensitive variable stays an unresolved #{Secret} token");
    }

    [Fact]
    public async Task ApplyYaml_PasswordOnArgvOnly_StillWorks_ForAgentsAndManualRuns()
    {
        if (OperatingSystem.IsWindows()) return;

        using var dir = new TempDir();

        var output = await RunApplyYamlAsync(dir, $"--password={Password}", null);

        output.ShouldContain(SecretValue);
    }

    private static async Task<string> RunApplyYamlAsync(TempDir dir, string passwordArg, string envPassword)
    {
        var yaml = dir.Write("deployment.yaml", "apiVersion: v1\nkind: ConfigMap\nmetadata:\n  name: t\ndata:\n  k: \"#{Secret}\"\n");
        dir.Write("variables.json", "{}");
        File.WriteAllBytes(Path.Combine(dir.Path, "sensitiveVariables.json"), EncryptLegacy("{\"Secret\":\"" + SecretValue + "\"}", Password));
        dir.WriteExecutable("kubectl", "#!/usr/bin/env bash\nfor a in \"$@\"; do if [ -f \"$a\" ]; then cat \"$a\"; fi; done\nexit 0\n");

        var psi = new ProcessStartInfo("dotnet") { WorkingDirectory = dir.Path, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };

        psi.ArgumentList.Add(typeof(Squid.Calamari.Commands.RunScriptCommand).Assembly.Location);
        psi.ArgumentList.Add("apply-yaml");
        psi.ArgumentList.Add($"--file={yaml}");
        psi.ArgumentList.Add($"--variables={Path.Combine(dir.Path, "variables.json")}");
        psi.ArgumentList.Add($"--sensitive={Path.Combine(dir.Path, "sensitiveVariables.json")}");
        psi.ArgumentList.Add(passwordArg);
        psi.Environment["PATH"] = dir.Path + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
        psi.Environment.Remove("SQUID_CALAMARI_SENSITIVE_PASSWORD");

        if (envPassword != null) psi.Environment["SQUID_CALAMARI_SENSITIVE_PASSWORD"] = envPassword;

        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();

        await process.WaitForExitAsync();

        var text = await stdout + await stderr;

        process.ExitCode.ShouldBe(0, text);

        return text;
    }

    private static byte[] EncryptLegacy(string plaintext, string password)
    {
        using var kdf = new Rfc2898DeriveBytes(password, Encoding.UTF8.GetBytes("SquidDep"), 1000);
        using var aes = Aes.Create();

        aes.Mode = CipherMode.CBC;
        aes.Padding = PaddingMode.PKCS7;
        aes.KeySize = 128;
        aes.BlockSize = 128;
        aes.Key = kdf.GetBytes(16);
        aes.GenerateIV();

        using var output = new MemoryStream();

        output.Write("IV__"u8);
        output.Write(aes.IV);

        using (var crypto = new CryptoStream(output, aes.CreateEncryptor(), CryptoStreamMode.Write, leaveOpen: true))
        using (var writer = new StreamWriter(crypto, Encoding.UTF8))
            writer.Write(plaintext);

        return output.ToArray();
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "squid-calamari-envpw-" + Guid.NewGuid().ToString("N"));

        public TempDir() => Directory.CreateDirectory(Path);

        public string Write(string name, string content)
        {
            var path = System.IO.Path.Combine(Path, name);

            File.WriteAllText(path, content);

            return path;
        }

        public void WriteExecutable(string name, string content)
        {
            var path = Write(name, content);

            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
