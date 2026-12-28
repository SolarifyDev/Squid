#!/usr/bin/env bash
# Render-level tests for the kubernetes-agent chart: RBAC scoping (Tentacle + script pods, both script-pod
# modes), the script-pod image pin, security contexts, and that an upgrade from the previous chart keeps
# every immutable field.
#
#   deploy/helm/kubernetes-agent/tests/template-test.sh [path-to-previous-chart]
#
# Needs only `helm`. The optional argument is an unpacked copy of the previously released chart (CI passes
# the one from the base branch); the upgrade-compat cases are skipped without it. Exits non-zero on the
# first failed assertion.
set -euo pipefail

CHART="$(cd "$(dirname "$0")/.." && pwd)"
PREVIOUS="${1:-}"
EXISTING_VALUES="$CHART/tests/values-existing-install.yaml"
PASSED=0

fail() { echo "FAIL: $CURRENT — $*" >&2; exit 1; }

render() { helm template r "$CHART" --namespace squid "$@"; }

# Renders and keeps the output in $OUT; usage: case_ "name" [helm args...]
case_() { CURRENT="$1"; shift; OUT="$(render "$@")" || fail "helm template failed"; PASSED=$((PASSED + 1)); }

has() { grep -qF -- "$1" <<< "$OUT" || fail "expected to find: $1"; }
lacks() { grep -qF -- "$1" <<< "$OUT" && fail "did not expect: $1"; return 0; }

# Every YAML document of one kind/name pair (documents are split on "---").
doc() { awk -v kind="kind: $1" -v name="  name: $2" 'BEGIN { RS = "\n---\n"; ORS = "\n---\n" } index($0, "\n" kind "\n") && index($0, "\n" name "\n") { print }' <<< "${3:-$OUT}"; }
doc_has() { grep -qF -- "$3" <<< "$(doc "$1" "$2")" || fail "$1/$2 should contain: $3"; }
doc_lacks() { grep -qF -- "$3" <<< "$(doc "$1" "$2")" && fail "$1/$2 should not contain: $3"; return 0; }
doc_absent() { [ -z "$(doc "$1" "$2")" ] || fail "$1/$2 should not render"; }
doc_present() { [ -n "$(doc "$1" "$2")" ] || fail "$1/$2 should render"; }
# metadata.namespace of each rendered document of a kind/name (the first "  namespace:" line of the doc).
namespaces_of() { awk -v kind="kind: $1" -v name="  name: $2" 'BEGIN { RS = "\n---\n" } index($0, "\n" kind "\n") && index($0, "\n" name "\n") { n = split($0, l, "\n"); for (i = 1; i <= n; i++) if (l[i] ~ /^  namespace: /) { print l[i]; break } }' <<< "$OUT" | sed 's/^  namespace: //' | sort | tr '\n' ' '; }

CURRENT="lint"; helm lint "$CHART" >/dev/null || fail "helm lint failed"; PASSED=$((PASSED + 1))

# ── Tentacle RBAC ────────────────────────────────────────────────────────────
case_ "default: tentacle gets a namespaced Role, not cluster-wide secrets/pods/configmaps"
[ "$(namespaces_of Role r-kubernetes-agent-tentacle)" = "squid " ] || fail "tentacle Role must live in the release namespace"
for resource in pods pods/log pods/status events secrets configmaps poddisruptionbudgets; do
  doc_has Role r-kubernetes-agent-tentacle "resources: [\"$resource\"]"
done
doc_has RoleBinding r-kubernetes-agent-tentacle "kind: Role"
doc Role r-kubernetes-agent-tentacle | grep -A1 -F 'resources: ["pods"]' | grep -qF '"patch"' || fail "Tentacle Role must allow Pod patch"
doc_has ClusterRole r-kubernetes-agent-tentacle 'resources: ["namespaces"]'
doc_has ClusterRole r-kubernetes-agent-tentacle 'resourceNames: ["squid"]'
for resource in secrets '"pods"' configmaps poddisruptionbudgets events; do
  doc_lacks ClusterRole r-kubernetes-agent-tentacle "$resource"
done

case_ "default: tentacle ClusterRoleBinding keeps its name and roleRef (immutable on upgrade)"
doc_has ClusterRoleBinding r-kubernetes-agent-tentacle "kind: ClusterRole"
doc_has ClusterRoleBinding r-kubernetes-agent-tentacle "name: r-kubernetes-agent-tentacle"

case_ "tentacle.rbac.clusterWide=true restores the previous cluster-wide rules and drops the Role" --set tentacle.rbac.clusterWide=true
for resource in pods pods/log pods/status events secrets configmaps poddisruptionbudgets namespaces; do
  doc_has ClusterRole r-kubernetes-agent-tentacle "resources: [\"$resource\"]"
done
doc_lacks ClusterRole r-kubernetes-agent-tentacle "resourceNames"
doc ClusterRole r-kubernetes-agent-tentacle | grep -A1 -F 'resources: ["pods"]' | grep -qF '"patch"' || fail "Tentacle ClusterRole must allow Pod patch"
doc_absent Role r-kubernetes-agent-tentacle
doc_absent RoleBinding r-kubernetes-agent-tentacle

case_ "values without a tentacle.rbac map (reuse-values from an old release) still render the default" --set tentacle.rbac=null
doc_present Role r-kubernetes-agent-tentacle

# ── Script pod RBAC ──────────────────────────────────────────────────────────
case_ "default: script pods keep the cluster-wide */*/* grant so deployments can create anything"
doc_has ClusterRole r-kubernetes-agent-script "nonResourceURLs"
doc_has ClusterRole r-kubernetes-agent-script "- '*'"
doc_has ClusterRoleBinding r-kubernetes-agent-script "kind: ClusterRole"
doc_absent Role r-kubernetes-agent-script
doc_absent RoleBinding r-kubernetes-agent-script

case_ "namespaced mode, no targetNamespaces: one Role+RoleBinding in the release namespace, no cluster pair" --set scriptPod.rbac.useNamespacedRoles=true
[ "$(namespaces_of Role r-kubernetes-agent-script)" = "squid " ] || fail "script Role namespaces: $(namespaces_of Role r-kubernetes-agent-script)"
# The watchdog binding also names the script ServiceAccount as its subject, hence the second "squid".
[ "$(namespaces_of RoleBinding r-kubernetes-agent-script)" = "squid squid " ] || fail "script RoleBinding namespaces: $(namespaces_of RoleBinding r-kubernetes-agent-script)"
doc_has RoleBinding r-kubernetes-agent-script "kind: Role"
doc_absent ClusterRole r-kubernetes-agent-script
doc_absent ClusterRoleBinding r-kubernetes-agent-script
doc_lacks Role r-kubernetes-agent-script "nonResourceURLs"
doc_has Role r-kubernetes-agent-script-watchdog 'verbs: ["delete"]'

case_ "default: no watchdog Role (the cluster-wide grant already covers it)"
doc_absent Role r-kubernetes-agent-script-watchdog
doc_absent RoleBinding r-kubernetes-agent-script-watchdog

case_ "namespaced mode with targetNamespaces: one Role+RoleBinding per namespace (deduplicated), subject stays in the release namespace" \
  --set scriptPod.rbac.useNamespacedRoles=true --set 'scriptPod.rbac.targetNamespaces={app-a,app-b,app-a}'
[ "$(namespaces_of Role r-kubernetes-agent-script)" = "app-a app-b " ] || fail "Role namespaces: $(namespaces_of Role r-kubernetes-agent-script)"
[ "$(namespaces_of RoleBinding r-kubernetes-agent-script)" = "app-a app-b squid " ] || fail "RoleBinding namespaces: $(namespaces_of RoleBinding r-kubernetes-agent-script)"
doc_has RoleBinding r-kubernetes-agent-script "name: r-kubernetes-agent-script"
doc_has RoleBinding r-kubernetes-agent-script "namespace: squid"
doc_lacks Role r-kubernetes-agent-script "nonResourceURLs"
doc_has Role r-kubernetes-agent-script "- '*'"
# The release namespace is not in targetNamespaces, yet script pods (and their watchdog sidecar) run there.
[ "$(namespaces_of Role r-kubernetes-agent-script-watchdog)" = "squid " ] || fail "watchdog Role must be in the release namespace: $(namespaces_of Role r-kubernetes-agent-script-watchdog)"
[ "$(namespaces_of RoleBinding r-kubernetes-agent-script-watchdog)" = "squid " ] || fail "watchdog RoleBinding must be in the release namespace"
doc_has Role r-kubernetes-agent-script-watchdog 'resources: ["pods"]'
doc_has Role r-kubernetes-agent-script-watchdog 'verbs: ["delete"]'
doc_lacks Role r-kubernetes-agent-script-watchdog "'*'"
doc_has RoleBinding r-kubernetes-agent-script-watchdog "name: r-kubernetes-agent-script-watchdog"
doc_has RoleBinding r-kubernetes-agent-script-watchdog "namespace: squid"

case_ "namespaced mode honours custom rules and still drops nonResourceURLs" \
  --set scriptPod.rbac.useNamespacedRoles=true --set 'scriptPod.rbac.targetNamespaces={app-a}' \
  --set-json 'scriptPod.rbac.clusterRole.rules=[{"apiGroups":["apps"],"resources":["deployments"],"verbs":["get"]},{"nonResourceURLs":["/healthz"],"verbs":["get"]}]'
doc_has Role r-kubernetes-agent-script "deployments"
doc_lacks Role r-kubernetes-agent-script "nonResourceURLs"
doc_lacks Role r-kubernetes-agent-script "healthz"
doc_absent ClusterRole r-kubernetes-agent-script

# ── Images ───────────────────────────────────────────────────────────────────
case_ "default script pod image is exactly today's tag-only bitnami/kubectl:latest (no digest that Docker Hub could stop serving)"
has '"ScriptPodImage": "bitnami/kubectl:latest",'
has 'value: "bitnami/kubectl:latest"'
lacks "@sha256:"

PINNED="registry.example.com/kubectl@sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef"
case_ "a digest-pinned override renders in both the config and the pod env (the validator accepts it silently)" --set scriptPod.image="$PINNED"
has "\"ScriptPodImage\": \"$PINNED\","
has "value: \"$PINNED\""
lacks "bitnami/kubectl"

case_ "explicit script pod image override still wins (tag-only keeps working, warns at runtime)" --set scriptPod.image=registry.example.com/kubectl:1.30
has 'value: "registry.example.com/kubectl:1.30"'
lacks "bitnami/kubectl"

case_ "tentacle, watchdog and nfs images default to the chart appVersion"
has 'image: "squidcd/squid-tentacle:1.0.0"'
has 'image: "squidcd/squid-watchdog:1.0.0"'
has 'image: "squidcd/nfs-server:1.0.0"'

# ── Pod security ─────────────────────────────────────────────────────────────
case_ "default: tentacle and watchdog drop privilege escalation but are not forced to non-root"
[ "$(grep -c 'allowPrivilegeEscalation: false' <<< "$OUT")" = "2" ] || fail "expected tentacle + watchdog containers to set allowPrivilegeEscalation=false"
lacks "runAsNonRoot"
lacks "readOnlyRootFilesystem"
doc_has StatefulSet r-kubernetes-agent-nfs "privileged: true"

case_ "securityContext can be removed per container" --set tentacle.securityContext=null --set watchdog.securityContext=null
lacks "allowPrivilegeEscalation"

case_ "isolateWorkspace stays false by default"
has 'Kubernetes__IsolateWorkspaceToEmptyDir'
grep -A1 'Kubernetes__IsolateWorkspaceToEmptyDir' <<< "$OUT" | grep -qF 'value: "false"' || fail "isolateWorkspace default changed"

case_ "clusterWide=true preserves the legacy ClusterRole plus Pod finalizer permissions (golden)" --set tentacle.rbac.clusterWide=true
[ "$(doc ClusterRole r-kubernetes-agent-tentacle | sed -n '/^rules:/,$p')" = "$(cat "$CHART/tests/legacy-tentacle-clusterrole.golden.yaml")" ] || fail "legacy ClusterRole drifted from tests/legacy-tentacle-clusterrole.golden.yaml"

# ── Existing install upgraded ────────────────────────────────────────────────
case_ "values file of an existing install (no new keys) renders with the new defaults" -f "$EXISTING_VALUES"
doc_present Role r-kubernetes-agent-tentacle
doc_present ClusterRoleBinding r-kubernetes-agent-script
has 'image: "squidcd/squid-tentacle:1.9.12"'
has 'value: "bitnami/kubectl:latest"'

if [ -n "$PREVIOUS" ]; then
  old() { helm template r "$PREVIOUS" --namespace squid -f "$EXISTING_VALUES" "$@"; }

  # Immutable fields: a ClusterRoleBinding roleRef (and the Deployment selector) cannot change in a helm
  # upgrade, so the same names/kinds must render before and after.
  roleref() { awk 'BEGIN { RS = "\n---\n" } index($0, "kind: ClusterRoleBinding") && index($0, "name: r-kubernetes-agent-'"$1"'\n") { s = index($0, "roleRef:"); print substr($0, s, index(substr($0, s), "subjects:") - 1) }' <<< "$2"; }
  selector() { awk '/^  selector:/ { on = 1 } /^  template:/ { on = 0 } on { print }' <<< "$(doc "$2" "$3" "$1")"; }

  CURRENT="upgrade: roleRefs and Deployment selector identical to the previous chart"
  OLD="$(old)"; NEW="$(render -f "$EXISTING_VALUES")"
  for binding in tentacle script; do
    [ -n "$(roleref "$binding" "$OLD")" ] || fail "could not read the previous $binding roleRef"
    [ "$(roleref "$binding" "$OLD")" = "$(roleref "$binding" "$NEW")" ] || fail "$binding ClusterRoleBinding roleRef changed (immutable on upgrade)"
  done
  [ -n "$(selector "$OLD" Deployment r-kubernetes-agent)" ] || fail "could not read the previous Deployment selector"
  [ "$(selector "$OLD" Deployment r-kubernetes-agent)" = "$(selector "$NEW" Deployment r-kubernetes-agent)" ] || fail "Deployment selector changed"
  [ "$(selector "$OLD" StatefulSet r-kubernetes-agent-nfs)" = "$(selector "$NEW" StatefulSet r-kubernetes-agent-nfs)" ] || fail "NFS StatefulSet selector changed"
  PASSED=$((PASSED + 1))

  CURRENT="upgrade: no resource kind/name rendered before disappears except through the Role split"
  names() { awk 'BEGIN { RS = "\n---\n" } { k = ""; n = ""; ns = split($0, l, "\n"); for (i = 1; i <= ns; i++) { if (l[i] ~ /^kind: /) k = l[i]; if (l[i] ~ /^  name: / && n == "") n = l[i] } if (k != "") print k " " n }' <<< "$1" | sort -u; }
  MISSING="$(comm -23 <(names "$OLD") <(names "$NEW"))"
  [ -z "$MISSING" ] || fail "resources dropped by the new chart: $MISSING"
  PASSED=$((PASSED + 1))

fi

echo "OK: $PASSED render checks passed${PREVIOUS:+ (including upgrade compatibility)}"
