using System;
using System.IO;
using System.Linq;
using Squid.Core.Services.DeploymentExecution.Infrastructure;
using Squid.Core.Settings.Scripts;
using Squid.UnitTests.Support;

namespace Squid.UnitTests.Services.Deployments.Kubernetes;

/// <summary>
/// The real <see cref="LocalProcessRunner"/> starting real processes: a script that runs on the server must not see the server's secrets in its
/// environment (the database connection string, Redis, the master key, the certificate, the JWT key), and must still see what it needs to work.
/// </summary>
[Collection(GlobalStateSerialisedCollection.Name)]
public sealed class LocalProcessRunnerSecretIsolationTests : IDisposable
{
    private const string Planted = "planted-server-secret-9f3a";

    private static readonly string[] SecretNames =
    {
        "ConnectionStrings__Default", "Security__VariableEncryption__MasterKey", "SelfCert__Base64", "SelfCert__Password", "Authentication__Jwt__SymmetricKey",
        "SQUID_DB", "SQUID_REDIS", "SQUID_ADMIN_PASSWORD", "Redis__ConnectionString", "SquidStore__ConnectionString", "Bootstrap__Admin__Password"
    };

    private readonly List<string> _set = new();

    private void Plant(string name, string value)
    {
        Environment.SetEnvironmentVariable(name, value);
        _set.Add(name);
    }

    public void Dispose()
    {
        foreach (var name in _set) Environment.SetEnvironmentVariable(name, null);
    }

    private static async Task<List<string>> EnvOfChildAsync(LocalProcessRunner runner, Dictionary<string, string> explicitVariables = null)
    {
        var result = await runner.RunAsync("bash", "-c \"env\"", Path.GetTempPath(), CancellationToken.None, environmentVariables: explicitVariables);

        result.Success.ShouldBeTrue();

        return result.LogLines;
    }

    // === Repro: a script reads the server's secrets ===

    [Fact]
    public async Task Script_CannotReadServerSecrets_FromItsEnvironment()
    {
        foreach (var name in SecretNames) Plant(name, Planted);

        var lines = await EnvOfChildAsync(new LocalProcessRunner());

        lines.ShouldNotContain(l => l.Contains(Planted), "a planted server secret reached the script's environment");

        foreach (var name in SecretNames)
            lines.ShouldNotContain(l => l.StartsWith(name + "=", StringComparison.Ordinal), $"{name} reached the script");
    }

    // === Non-breaking: what a working script needs is still there ===

    // A variable an operator set on the server for their scripts is not a Squid secret and keeps reaching the script, whatever its name looks like.
    [Theory]
    [InlineData("DOCKER_PASSWORD", "dp")]
    [InlineData("MY_TOOL_TOKEN", "tt")]
    [InlineData("DB_PASSWORD", "dbp")]
    [InlineData("GITHUB_PRIVATE_KEY", "pk")]
    [InlineData("SOME_OTHER_SERVER_TOKEN", "st")]
    [InlineData("SQUID_API_KEY", "ak")]
    [InlineData("ASPNETCORE_ENVIRONMENT", "Production")]
    [InlineData("MYAPP_ANYTHING", "any")]
    public async Task Script_StillInherits_AnOperatorVariable(string name, string value)
    {
        Plant(name, value);

        var lines = await EnvOfChildAsync(new LocalProcessRunner());

        lines.ShouldContain($"{name}={value}");
    }

    [Theory]
    [InlineData("HTTPS_PROXY", "http://proxy.corp:3128")]
    [InlineData("HTTP_PROXY", "http://proxy.corp:3128")]
    [InlineData("NO_PROXY", "localhost,10.0.0.0/8")]
    [InlineData("https_proxy", "http://proxy.corp:3128")]
    [InlineData("http_proxy", "http://proxy.corp:3128")]
    [InlineData("no_proxy", "localhost")]
    [InlineData("AWS_REGION", "ap-east-1")]
    [InlineData("AWS_DEFAULT_REGION", "ap-east-1")]
    [InlineData("AWS_ROLE_ARN", "arn:aws:iam::111122223333:role/irsa")]
    [InlineData("AWS_WEB_IDENTITY_TOKEN_FILE", "/var/run/secrets/eks/token")]
    [InlineData("AWS_CONTAINER_CREDENTIALS_FULL_URI", "http://169.254.170.23/v1/credentials")]
    [InlineData("AWS_ENDPOINT_URL_STS", "https://sts.example.internal")]
    [InlineData("AZURE_CLIENT_ID", "azure-client")]
    [InlineData("AZURE_FEDERATED_TOKEN_FILE", "/var/run/secrets/azure/tokens/azure-identity-token")]
    [InlineData("CLOUDSDK_CORE_PROJECT", "proj")]
    [InlineData("GOOGLE_APPLICATION_CREDENTIALS", "/etc/gcp/key.json")]
    [InlineData("KUBECONFIG", "/etc/kube/config")]
    [InlineData("KUBERNETES_SERVICE_HOST", "10.96.0.1")]
    [InlineData("SSL_CERT_FILE", "/etc/ssl/corp.pem")]
    [InlineData("DOTNET_ROOT", "/usr/share/dotnet")]
    [InlineData("DOTNET_CLI_TELEMETRY_OPTOUT", "1")]
    [InlineData("LC_ALL", "C.UTF-8")]
    [InlineData("TZ", "UTC")]
    [InlineData("HELM_CACHE_HOME", "/tmp/helm")]
    [InlineData("SQUID_CALAMARI_SCRIPT_TIMEOUT_MINUTES", "45")]
    [InlineData("SQUID_CALAMARI_REWRITER_MAX_FILE_SIZE_MB", "64")]
    [InlineData("SQUID_SENSITIVE_VAR_DECRYPT_LEGACY_ACCEPT", "1")]
    public async Task Script_StillInherits_WhatItNeeds(string name, string value)
    {
        Plant(name, value);

        var lines = await EnvOfChildAsync(new LocalProcessRunner());

        lines.ShouldContain($"{name}={value}");
    }

    [Fact]
    public async Task Script_StillInherits_PathAndHome_Unchanged()
    {
        var lines = await EnvOfChildAsync(new LocalProcessRunner());

        lines.ShouldContain($"PATH={Environment.GetEnvironmentVariable("PATH")}");

        var home = Environment.GetEnvironmentVariable("HOME");

        if (!string.IsNullOrEmpty(home)) lines.ShouldContain($"HOME={home}");
    }

    [Fact]
    public async Task ProxyVariables_ReachAToolOnPath()
    {
        Plant("HTTPS_PROXY", "http://proxy.corp:3128");
        Plant("NO_PROXY", "localhost");

        var dir = Path.Combine(Path.GetTempPath(), "squid-iso-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var stub = Path.Combine(dir, "kubectl");
            File.WriteAllText(stub, "#!/bin/bash\necho \"kubectl-saw proxy=$HTTPS_PROXY no=$NO_PROXY\"\n");
            File.SetUnixFileMode(stub, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

            var path = dir + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
            var result = await new LocalProcessRunner().RunAsync("bash", "-c \"kubectl get pods\"", dir, CancellationToken.None, environmentVariables: new Dictionary<string, string> { ["PATH"] = path });

            result.LogLines.ShouldContain("kubectl-saw proxy=http://proxy.corp:3128 no=localhost");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public async Task SquidCalamari_StillRuns_AScriptThroughTheRunner()
    {
        foreach (var name in SecretNames) Plant(name, Planted);

        var dll = Path.Combine(AppContext.BaseDirectory, "squid-calamari.dll");
        var dir = Path.Combine(Path.GetTempPath(), "squid-iso-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        try
        {
            var script = Path.Combine(dir, "s.sh");
            File.WriteAllText(script, "echo calamari-ran\nenv\n");

            var result = await new LocalProcessRunner().RunAsync("dotnet", $"\"{dll}\" run-script --script=\"{script}\"", dir, CancellationToken.None);

            result.Success.ShouldBeTrue(string.Join('\n', result.LogLines));
            result.LogLines.ShouldContain(l => l.Contains("calamari-ran"));
            result.LogLines.ShouldNotContain(l => l.Contains(Planted), "a server secret reached a script run by squid-calamari");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // === The caller's own variables are the script's context, never filtered ===

    [Fact]
    public async Task ExplicitVariables_ArePassedThrough_AndOverrideInherited()
    {
        Plant("KUBECONFIG", "/inherited");

        var lines = await EnvOfChildAsync(new LocalProcessRunner(), new Dictionary<string, string> { ["KUBECONFIG"] = "/explicit", ["SQUID_ANYTHING"] = "x", ["MY_CUSTOM"] = "y" });

        lines.ShouldContain("KUBECONFIG=/explicit");
        lines.ShouldContain("SQUID_ANYTHING=x");
        lines.ShouldContain("MY_CUSTOM=y");
    }

    // === The operator can hide more; Squid's secrets stay hidden either way ===

    [Fact]
    public async Task OperatorDenyList_HidesANamedVariable_AndAPrefix()
    {
        Plant("MY_TOOL_HOME", "/opt/mytool");
        Plant("MYORG_FEATURE", "on");
        Plant("KEEP_ME", "yes");

        var runner = new LocalProcessRunner(new ScriptEnvironmentSetting { AdditionalDeniedNames = new[] { "MY_TOOL_HOME" }, AdditionalDeniedPrefixes = new[] { "MYORG_" } });

        var lines = await EnvOfChildAsync(runner);

        lines.ShouldNotContain("MY_TOOL_HOME=/opt/mytool");
        lines.ShouldNotContain("MYORG_FEATURE=on");
        lines.ShouldContain("KEEP_ME=yes");
    }

    [Fact]
    public async Task OperatorSetting_CannotLetAServerSecretThrough()
    {
        foreach (var name in SecretNames) Plant(name, Planted);

        var lines = await EnvOfChildAsync(new LocalProcessRunner(new ScriptEnvironmentSetting { AdditionalDeniedNames = new[] { "SOMETHING_ELSE" } }));

        lines.ShouldNotContain(l => l.Contains(Planted));
    }
}
