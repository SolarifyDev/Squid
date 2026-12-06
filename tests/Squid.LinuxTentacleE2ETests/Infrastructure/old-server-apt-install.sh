if [ "$INSTALL_OK" != "1" ]; then
  if command -v apt-get >/dev/null 2>&1 && [ -f /etc/apt/sources.list.d/squid.list ]; then
    # FROZEN: the apt install block exactly as a Squid server of 1.9.9 - 1.9.12 renders it (AptUpgradeMethod at e8c00c50, target
    # version 1.9.9). It knows the standalone package-install helper (decided by the FILE existing) and the legacy wildcard
    # commands, and nothing else. Do not "update" this file: it stands for servers that are already deployed.
    if [ -x "/usr/libexec/squid-tentacle/package-install" ]; then
      if sudo -n "/usr/libexec/squid-tentacle/package-install" apt "1.9.9"; then
        INSTALL_OK=1
        INSTALL_METHOD=apt
        echo "[upgrade-method:apt] Installed squid-tentacle=1.9.9 via apt (package-install helper)"
      else
        echo "[upgrade-method:apt] package-install helper failed (exit $?); falling through to next method"
      fi
    else
      if sudo apt-get update -qq \
             -o Dir::Etc::sourcelist=sources.list.d/squid.list \
             -o Dir::Etc::sourceparts=- \
             -o APT::Get::List-Cleanup=0 \
             -o Acquire::http::Timeout=60 \
             -o Acquire::Retries=1 \
          && sudo apt-get install -y --allow-downgrades \
                 -o Acquire::http::Timeout=120 \
                 -o Acquire::Retries=1 \
                 "squid-tentacle=1.9.9"; then
        INSTALL_OK=1
        INSTALL_METHOD=apt
        echo "[upgrade-method:apt] Installed squid-tentacle=1.9.9 via apt"
      else
        echo "[upgrade-method:apt] apt-get install failed (exit $?); falling through to next method"
      fi
    fi
  else
    echo "[upgrade-method:apt] Skipped: apt-get not found OR /etc/apt/sources.list.d/squid.list missing"
  fi
fi
