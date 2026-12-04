// Run inside the built image as a Kubernetes pod, as root (the account the server runs as), by kind-pod-token-e2e.sh:
//   dotnet-script /check/pod-token-check.csx
//
// It asks the server's own ScriptRunnerUser for its decision (the real probe, started as squid-runner, against the token the real kubelet mounted with the pod's
// securityContext), and independently asks the operating system whether squid-runner can read that token. One RESULT line per fact; the shell script compares them.
//
// Squid.Core is loaded and called by reflection on purpose, for the same reason as runner-isolation-check.csx: a compile-time reference is what failed in CI.
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;

AppDomain.CurrentDomain.AssemblyResolve += (_, args) =>
{
    var path = Path.Combine("/app", new AssemblyName(args.Name).Name + ".dll");
    return File.Exists(path) ? Assembly.LoadFrom(path) : null;
};

const string Token = "/var/run/secrets/kubernetes.io/serviceaccount/token";

string Run(string file, params string[] arguments)
{
    var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
    foreach (var argument in arguments) psi.ArgumentList.Add(argument);
    using var process = Process.Start(psi);
    var output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
    process.WaitForExit();
    return $"{process.ExitCode}|{output.Trim()}";
}

Console.WriteLine($"RESULT token-mounted={(File.Exists(Token) ? "yes" : "no")}");
Console.WriteLine($"RESULT token-stat={(File.Exists(Token) ? Run("stat", "-L", "-c", "%a %u:%g", Token).Split('|')[1] : "none")}");
Console.WriteLine($"RESULT runner-can-read={(File.Exists(Token) ? (Run("runuser", "-u", "squid-runner", "--", "test", "-r", Token).StartsWith("0|") ? "yes" : "no") : "none")}");

var core = Assembly.LoadFrom("/app/Squid.Core.dll");
var type = core.GetType("Squid.Core.Services.DeploymentExecution.Infrastructure.ScriptRunnerUser", throwOnError: true);
var detect = type.GetMethod("Detect", BindingFlags.NonPublic | BindingFlags.Static) ?? throw new InvalidOperationException("ScriptRunnerUser.Detect not found; update pod-token-check.csx");
var decision = detect.Invoke(null, null);
var identity = decision.GetType().GetProperty("Identity").GetValue(decision);
var retry = (bool)decision.GetType().GetProperty("Retry").GetValue(decision);

Console.WriteLine($"RESULT isolation={(identity != null ? "on" : "off")}");
Console.WriteLine($"RESULT retry={(retry ? "yes" : "no")}");
Console.WriteLine($"RESULT reason={decision.GetType().GetProperty("Reason").GetValue(decision)}");
