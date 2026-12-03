namespace Squid.Core.Services.DeploymentExecution.Infrastructure;

public sealed class CalamariPayload
{
    public string PackageFileName { get; init; }
    public byte[] PackageBytes { get; init; }
    public byte[] VariableBytes { get; init; }
    public byte[] SensitiveBytes { get; init; }
    public string SensitivePassword { get; init; }
    public string TemplateBody { get; init; }

    /// <summary>The environment variable squid-calamari reads the sensitive-variable password from (it wins over <c>--password=</c>). Paired with the constant on the Calamari side.</summary>
    public const string SensitivePasswordEnvVar = "SQUID_CALAMARI_SENSITIVE_PASSWORD";

    /// <summary>Agents get the password on the command line (an old Calamari there may not read the environment). A server-local run passes <paramref name="passwordViaEnvironment"/> and delivers it with <see cref="PasswordEnvironment"/> instead, so it never sits in argv, where every other script on the server can read it.</summary>
    public string FillTemplate(string packagePath, string variablePath, string sensitivePath, bool passwordViaEnvironment = false)
        => TemplateBody
            .Replace("{{PackageFilePath}}", packagePath, StringComparison.Ordinal)
            .Replace("{{VariableFilePath}}", variablePath, StringComparison.Ordinal)
            .Replace("{{SensitiveVariableFile}}", string.IsNullOrEmpty(SensitivePassword) ? string.Empty : sensitivePath, StringComparison.Ordinal)
            .Replace("{{SensitiveVariablePassword}}", passwordViaEnvironment ? string.Empty : SensitivePassword, StringComparison.Ordinal);

    /// <summary>The environment that carries the password for a run whose template was filled with <c>passwordViaEnvironment: true</c>; null when there is no password.</summary>
    public Dictionary<string, string> PasswordEnvironment()
        => string.IsNullOrEmpty(SensitivePassword) ? null : new Dictionary<string, string> { [SensitivePasswordEnvVar] = SensitivePassword };
}
