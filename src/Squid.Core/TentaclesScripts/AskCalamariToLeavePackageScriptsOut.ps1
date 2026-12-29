# Before the package is unpacked: an older squid-calamari does not know that the scripts in it are to be left out, and would run them.
$askedCalamari = Get-Command "squid-calamari" -ErrorAction SilentlyContinue

if ($null -ne $askedCalamari) {
    $calamariHelp = ''
    try { $calamariHelp = (& $askedCalamari.Source deploy-package --help 2>$null | Out-String) } catch { }

    if (-not "$calamariHelp".Contains('Squid.Action.Package.RunPackageScripts')) {
        Write-Output '##squid[publishFailure code="YWdlbnRfdG9vX29sZA=="]' # agent_too_old
        [Console]::Error.WriteLine("The package has scripts (PreDeploy or PostDeploy) that are not to be run, and the agent on this server is too old to leave them out. Nothing was unpacked. Update the agent, then publish again.")
        Exit 1
    }
}

