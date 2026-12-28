// Run inside the built image, as root (the account the server runs as), by e2e-test.sh's `isolation` scenario:
//   docker exec <container> dotnet-script /tmp/runner-isolation-check.csx
//
// It drives the server's own LocalProcessRunner (the code every server-local script goes through) with a probe script and prints one RESULT line per fact.
// The runner starts the script however the server would: as the unprivileged squid-runner account when the image has it and it works.
//
// Squid.Core is loaded and called by reflection on purpose: dotnet-script compiles the script before it runs, and a compile-time reference to Squid.Core (and the
// framework assemblies its signatures name) is exactly what failed in CI. Only BCL types are named here, so nothing depends on how dotnet-script resolves `#r`.
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

AppDomain.CurrentDomain.AssemblyResolve += (_, args) =>
{
    var path = Path.Combine("/app", new AssemblyName(args.Name).Name + ".dll");
    return File.Exists(path) ? Assembly.LoadFrom(path) : null;
};

const string Probe = @"#!/bin/bash
echo RESULT user=$(id -un)
echo RESULT home=$HOME
if id -G | tr ' ' '\n' | grep -qx 0; then echo RESULT groups-include-root=yes; else echo RESULT groups-include-root=no; fi
echo RESULT umask=$(umask)
if cat /proc/1/environ >/dev/null 2>&1; then echo RESULT proc1-environ=READABLE; else echo RESULT proc1-environ=denied; fi
if cat /app/appsettings.json >/dev/null 2>&1; then echo RESULT appsettings=READABLE; else echo RESULT appsettings=denied; fi
if printenv | grep -q planted-secret-for-e2e; then echo RESULT own-env-secret=VISIBLE; else echo RESULT own-env-secret=hidden; fi
echo RESULT operator-var=${E2E_OPERATOR_VAR:-missing}
touch ./workdir-write-probe && echo RESULT workdir=writable || echo RESULT workdir=NOT-writable
f=$(mktemp) && echo RESULT mktemp=ok || echo RESULT mktemp=FAILED
mkdir -p ""$HOME/.probe"" && echo RESULT home-write=ok || echo RESULT home-write=FAILED
kubectl config set-cluster c --server=https://127.0.0.1:1 --kubeconfig ./kc >/dev/null && kubectl --kubeconfig ./kc config view --raw | grep -q 127.0.0.1 && echo RESULT kubectl-kubeconfig=ok || echo RESULT kubectl-kubeconfig=FAILED
kubectl version --client >/dev/null 2>&1 && echo RESULT kubectl=ok || echo RESULT kubectl=FAILED
helm version >/dev/null 2>&1 && echo RESULT helm=ok || echo RESULT helm=FAILED
aws --version >/dev/null 2>&1 && echo RESULT aws=ok || echo RESULT aws=FAILED
pwsh -NoProfile -NonInteractive -Command '$PSVersionTable.PSVersion.ToString()' >/dev/null 2>&1 && echo RESULT pwsh=ok || echo RESULT pwsh=FAILED
dotnet-script --version >/dev/null 2>&1 && echo RESULT dotnet-script=ok || echo RESULT dotnet-script=FAILED
/squid/bin/squid-calamari --help >/dev/null 2>&1 && echo RESULT squid-calamari=ok || echo RESULT squid-calamari=FAILED
echo 'echo calamari-ran' > ./calamari.sh && /squid/bin/squid-calamari run-script --script=./calamari.sh 2>&1 | grep -q calamari-ran && echo RESULT calamari-run-script=ok || echo RESULT calamari-run-script=FAILED
";

var workDir = Path.Combine(Path.GetTempPath(), "squid-exec", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(workDir);

var scriptPath = Path.Combine(workDir, "probe.sh");
File.WriteAllText(scriptPath, Probe.Replace("\r", ""));

var core = Assembly.LoadFrom("/app/Squid.Core.dll");
var runnerType = core.GetType("Squid.Core.Services.DeploymentExecution.Infrastructure.LocalProcessRunner", throwOnError: true);
var runner = Activator.CreateInstance(runnerType, new object[] { null });

// RunAsync(string executable, string arguments, string workDir, CancellationToken ct, TimeSpan? timeout, SensitiveValueMasker masker, Dictionary<string,string> environmentVariables, ScriptOutputSink outputSink)
var runAsync = runnerType.GetMethod("RunAsync", BindingFlags.Public | BindingFlags.Instance);
var task = (Task)runAsync.Invoke(runner, new object[] { "bash", "\"" + scriptPath + "\"", workDir, CancellationToken.None, (TimeSpan?)TimeSpan.FromMinutes(2), null, null, null });

await task;

var result = task.GetType().GetProperty("Result").GetValue(task);
var logLines = (IEnumerable<string>)result.GetType().GetProperty("LogLines").GetValue(result);
var exitCode = (int)result.GetType().GetProperty("ExitCode").GetValue(result);

foreach (var line in logLines) Console.WriteLine(line);

Console.WriteLine("RESULT exit=" + exitCode);

// A folder squid-runner pre-created where the server expects a private root (a real second uid, which a unit test cannot make) must not be used, and the root the server
// picks instead must be closed to the runner.
var squat = Path.Combine(Path.GetTempPath(), "squid-e2e-squat");
var made = System.Diagnostics.Process.Start("runuser", new[] { "-u", "squid-runner", "--", "mkdir", squat });
made.WaitForExit();

var resolve = core.GetType("Squid.Core.Services.Common.ServerPrivateDirectory", throwOnError: true).GetMethod("Resolve", BindingFlags.Public | BindingFlags.Static);
var resolved = (string)resolve.Invoke(null, new object[] { "squid-e2e-squat", Enum.ToObject(resolve.GetParameters()[1].ParameterType, 448) });

Console.WriteLine("RESULT squatted-private-root=" + (made.ExitCode == 0 && resolved != squat && Directory.Exists(resolved) ? "refused" : "USED:" + resolved));

var listed = System.Diagnostics.Process.Start("runuser", new[] { "-u", "squid-runner", "--", "ls", resolved });
listed.WaitForExit();

Console.WriteLine("RESULT private-root-listing=" + (listed.ExitCode != 0 ? "denied" : "READABLE"));
Directory.Delete(workDir, true);
