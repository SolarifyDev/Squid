#!/bin/bash
# Prints the SquidWeb ref the all-in-one image bundles: the given ref when one is passed, otherwise the
# highest x.y.z release tag. Plain git, so the web UI repository can live on any git host.
#
#   deploy/docker/squid/squidweb-ref.sh <repo-url> [ref]
set -euo pipefail

repo="$1"
ref="${2:-}"

latest_release_tag() {
  git ls-remote --tags --refs "$repo" | sed 's#.*refs/tags/##' | grep -E '^[0-9]+\.[0-9]+\.[0-9]+$' | sort -V | tail -n 1
}

[ -n "$ref" ] || ref="$(latest_release_tag)"

if [ -z "$ref" ]; then
  echo "No x.y.z release tag found in $repo" >&2
  exit 1
fi

echo "$ref"
