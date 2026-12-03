if [ "$INSTALL_OK" != "1" ]; then
  YUM_BIN=""
  if   command -v dnf >/dev/null 2>&1; then YUM_BIN=dnf
  elif command -v yum >/dev/null 2>&1; then YUM_BIN=yum
  fi
  if [ -n "$YUM_BIN" ] && [ -f /etc/yum.repos.d/squid-tentacle.repo ]; then
    # FROZEN: the yum/dnf install block exactly as a Squid server of 1.9.9 - 1.9.12 renders it (YumUpgradeMethod at e8c00c50, target
    # version 1.9.9-1). It knows the standalone package-install helper (decided by the FILE existing) and the legacy wildcard
    # command, and nothing else. Do not "update" this file: it stands for servers that are already deployed.
    if [ -x "/usr/libexec/squid-tentacle/package-install" ]; then
      if sudo -n "/usr/libexec/squid-tentacle/package-install" "$YUM_BIN" "1.9.9-1"; then
        INSTALL_OK=1
        INSTALL_METHOD=yum
        echo "[upgrade-method:yum] Installed squid-tentacle-1.9.9-1 via $YUM_BIN (package-install helper)"
      else
        echo "[upgrade-method:yum] package-install helper failed (exit $?); falling through to next method"
      fi
    else
      if sudo $YUM_BIN install -y "squid-tentacle-1.9.9-1"; then
        INSTALL_OK=1
        INSTALL_METHOD=yum
        echo "[upgrade-method:yum] Installed squid-tentacle-1.9.9-1 via $YUM_BIN"
      else
        echo "[upgrade-method:yum] $YUM_BIN install failed (exit $?); falling through to next method"
      fi
    fi
  else
    echo "[upgrade-method:yum] Skipped: dnf/yum not found OR /etc/yum.repos.d/squid-tentacle.repo missing"
  fi
fi
