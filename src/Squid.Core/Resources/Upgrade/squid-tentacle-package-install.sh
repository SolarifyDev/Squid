#!/bin/sh
# squid-tentacle package-install helper. Installed by install-tentacle.sh,
# root-owned 0755. The in-UI upgrade runs it through sudo as the service
# user, so it is the ONLY package-manager entry point that user has:
#   package-install apt|dnf|yum VERSION
# VERSION is the full package version (rpm: VERSION-RELEASE). It must start
# with a digit and contain only [A-Za-z0-9._+~-]: no spaces, newlines, '/',
# '=', ':' or globs, so it can never smuggle in a second package, a local
# .deb/.rpm path or a package-manager option.
set -eu
SAFE_PATH=/usr/sbin:/usr/bin:/sbin:/bin
PATH=$SAFE_PATH
LC_ALL=C
export PATH LC_ALL
usage() { echo "usage: package-install apt|dnf|yum VERSION" >&2; exit 64; }
[ "$#" -eq 2 ] || usage
MANAGER=$1
VERSION=$2
case "$VERSION" in
    ''|[!0-9]*|*[!A-Za-z0-9._+~-]*) echo "package-install: rejected version" >&2; exit 65 ;;
esac
[ "${#VERSION}" -le 64 ] || { echo "package-install: rejected version (too long)" >&2; exit 65; }
case "$MANAGER" in
    apt)
        env -i PATH="$SAFE_PATH" apt-get update -qq -o Dir::Etc::sourcelist=sources.list.d/squid.list -o Dir::Etc::sourceparts=- -o APT::Get::List-Cleanup=0 -o Acquire::http::Timeout=60 -o Acquire::Retries=1
        exec env -i PATH="$SAFE_PATH" DEBIAN_FRONTEND=noninteractive apt-get install -y --allow-downgrades -o Acquire::http::Timeout=120 -o Acquire::Retries=1 "squid-tentacle=$VERSION"
        ;;
    dnf|yum)
        exec env -i PATH="$SAFE_PATH" "$MANAGER" install -y "squid-tentacle-$VERSION"
        ;;
    *) usage ;;
esac
