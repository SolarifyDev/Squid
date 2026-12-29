#!/usr/bin/env bash
# Before the package is unpacked: an older squid-calamari does not know that the scripts in it are to be left out, and would run them.
set -euo pipefail

export PATH="/squid/bin:$PATH"

if command -v squid-calamari >/dev/null 2>&1; then
    CALAMARI_HELP="$(squid-calamari deploy-package --help 2>/dev/null </dev/null || true)"

    if [[ "$CALAMARI_HELP" != *"Squid.Action.Package.RunPackageScripts"* ]]; then
        echo '##squid[publishFailure code="YWdlbnRfdG9vX29sZA=="]' # agent_too_old
        echo "The package has scripts (PreDeploy or PostDeploy) that are not to be run, and the agent on this server is too old to leave them out. Nothing was unpacked. Update the agent, then publish again." >&2
        exit 1
    fi
fi

