// Run inside the built image, as root (the account the server runs as), by e2e-test.sh's `isolation` scenario:
//   docker exec <container> dotnet-script /tmp/runner-isolation-check.csx
//
// It drives the server's own LocalProcessRunner (the code every server-local script goes through) with a probe script and prints one RESULT line per fact.
// The runner starts the script however the server would: as the unprivileged squid-runner account when the image has it and it works.
using System;
using System.IO;
using System.Reflection;
using System.Threading;
using Squid.Core.Services.DeploymentExecution.Infrastructure;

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

var result = await new LocalProcessRunner().RunAsync("bash", "\"" + scriptPath + "\"", workDir, CancellationToken.None, TimeSpan.FromMinutes(2));

foreach (var line in result.LogLines) Console.WriteLine(line);

Console.WriteLine("RESULT exit=" + result.ExitCode);
Directory.Delete(workDir, true);
