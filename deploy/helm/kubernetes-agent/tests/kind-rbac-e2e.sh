#!/usr/bin/env bash
# Real-cluster proof of the kubernetes-agent chart's RBAC, against whatever cluster the current kubectl
# context points at (CI: Kind). Nothing here relies on the rendered YAML: every claim is asked of the API
# server (SubjectAccessReview via `kubectl auth can-i`) or demonstrated by really creating/denying objects
# as the Tentacle and script-pod ServiceAccounts.
#
#   deploy/helm/kubernetes-agent/tests/kind-rbac-e2e.sh <previous-chart-dir>
#
# Flow: install the PREVIOUS chart with an existing-install values file -> `helm upgrade` to this chart with
# the same values (fails if any immutable field such as a roleRef changed) -> narrowed Tentacle RBAC ->
# legacy clusterWide toggle -> namespaced script-pod mode -> back to the default.
# The Tentacle pod itself is a placeholder image: only RBAC objects are under test, not the agent runtime.
set -euo pipefail

CHART="$(cd "$(dirname "$0")/.." && pwd)"
PREVIOUS="${1:?path to the previous chart (unpacked) is required}"
NS=squid-agent
REL=agent
TENTACLE_SA="system:serviceaccount:$NS:$REL-kubernetes-agent-tentacle"
SCRIPT_SA="system:serviceaccount:$NS:$REL-kubernetes-agent-script"
PLACEHOLDER=(--set tentacle.image.repository=registry.k8s.io/pause --set tentacle.image.tag=3.9 \
  --set watchdog.enabled=false --set workspace.storageClassName=standard)
EXISTING=(-f "$CHART/tests/values-existing-install.yaml" --set tentacle.image.tag=3.9)

fail() { echo "FAIL: $*" >&2; exit 1; }
step() { echo; echo "== $*"; }

# can <yes|no> <sa> <verb> <resource> [kubectl args...]
can() {
  local want="$1" sa="$2"; shift 2
  local got; got="$(kubectl auth can-i --as="$sa" "$@" 2>/dev/null || true)"
  [ "$got" = "$want" ] || fail "$sa can-i $* -> '$got', expected '$want'"
  echo "ok: $sa can-i $* = $want"
}

upgrade() { helm upgrade --install "$REL" "$CHART" -n "$NS" "${EXISTING[@]}" "${PLACEHOLDER[@]}" "$@" >/dev/null; }

kubectl create namespace "$NS" >/dev/null 2>&1 || true
kubectl create namespace team-a >/dev/null 2>&1 || true
kubectl create namespace team-b >/dev/null 2>&1 || true

step "install the PREVIOUS chart with an existing-install values file"
helm install "$REL" "$PREVIOUS" -n "$NS" "${EXISTING[@]}" "${PLACEHOLDER[@]}" >/dev/null

step "helm upgrade to this chart, same values (immutable roleRef / selector must not break it)"
upgrade
kubectl get role "$REL-kubernetes-agent-tentacle" -n "$NS" >/dev/null || fail "tentacle Role missing after upgrade"

step "Tentacle can still do everything it does in its own namespace"
for resource in pods secrets configmaps; do
  for verb in create get list delete; do can yes "$TENTACLE_SA" "$verb" "$resource" -n "$NS"; done
done
# The agent only reads and creates its PodDisruptionBudget (PodDisruptionBudgetManager), as the previous chart granted.
for verb in get create; do can yes "$TENTACLE_SA" "$verb" poddisruptionbudgets -n "$NS"; done
can yes "$TENTACLE_SA" get pods/log -n "$NS"
can yes "$TENTACLE_SA" list events -n "$NS"
can yes "$TENTACLE_SA" watch pods -n "$NS"
can yes "$TENTACLE_SA" patch pods -n "$NS"
can yes "$TENTACLE_SA" get "namespace/$NS"

step "Tentacle no longer has cluster-wide power"
can no "$TENTACLE_SA" list secrets -n kube-system
can no "$TENTACLE_SA" get secrets -n team-a
can no "$TENTACLE_SA" create pods -n default
can no "$TENTACLE_SA" patch pods -n default
can no "$TENTACLE_SA" list pods --all-namespaces
can no "$TENTACLE_SA" delete configmaps -n kube-system
can no "$TENTACLE_SA" get namespace/kube-system

step "real objects: allowed in the release namespace, forbidden elsewhere"
kubectl --as="$TENTACLE_SA" create secret generic probe-secret -n "$NS" --from-literal=k=v >/dev/null || fail "tentacle could not create a secret in its own namespace"
kubectl --as="$TENTACLE_SA" delete secret probe-secret -n "$NS" >/dev/null || fail "tentacle could not delete a secret in its own namespace"
if kubectl --as="$TENTACLE_SA" create secret generic probe-secret -n team-a --from-literal=k=v 2>/dev/null; then fail "tentacle created a secret in another namespace"; fi

step "Tentacle can release a deleting Pod and Kubernetes collects its activation ConfigMap"
kubectl --as="$TENTACLE_SA" create -n "$NS" -f - >/dev/null <<'YAML'
apiVersion: v1
kind: Pod
metadata:
  name: finalizer-probe
  finalizers: [squid.io/script-stop-evidence]
spec:
  nodeSelector: {squid.io/rbac-test: unschedulable}
  restartPolicy: Never
  containers:
    - {name: script, image: 'registry.k8s.io/pause:3.9'}
YAML
UID_PROBE="$(kubectl get pod finalizer-probe -n "$NS" -o jsonpath='{.metadata.uid}')"
kubectl --as="$TENTACLE_SA" create -n "$NS" -f - >/dev/null <<YAML
apiVersion: v1
kind: ConfigMap
metadata:
  name: activation-probe
  ownerReferences:
    - {apiVersion: v1, kind: Pod, name: finalizer-probe, uid: "$UID_PROBE"}
YAML
kubectl --as="$TENTACLE_SA" delete pod finalizer-probe -n "$NS" --wait=false >/dev/null
VERSION="$(kubectl get pod finalizer-probe -n "$NS" -o jsonpath='{.metadata.resourceVersion}')"
kubectl --as="$TENTACLE_SA" patch pod finalizer-probe -n "$NS" --type=json -p "[
  {\"op\":\"test\",\"path\":\"/metadata/uid\",\"value\":\"$UID_PROBE\"},
  {\"op\":\"test\",\"path\":\"/metadata/resourceVersion\",\"value\":\"$VERSION\"},
  {\"op\":\"remove\",\"path\":\"/metadata/finalizers/0\"}]" >/dev/null
kubectl wait --for=delete -n "$NS" pod/finalizer-probe configmap/activation-probe --timeout=60s

step "script pods keep the default cluster-wide grant (deployments can create anything), with the default image"
can yes "$SCRIPT_SA" '*' '*' --all-namespaces
IMAGE="$(helm template "$REL" "$CHART" -n "$NS" | grep -o '"ScriptPodImage": "[^"]*"' | head -1 | cut -d'"' -f4)"
[ "$IMAGE" = "bitnami/kubectl:latest" ] || fail "default script pod image changed: $IMAGE"
kubectl run script-probe -n "$NS" --image="$IMAGE" --restart=Never --overrides="{\"spec\":{\"serviceAccountName\":\"$REL-kubernetes-agent-script\"}}" -- get namespaces -o name >/dev/null
kubectl wait pod/script-probe -n "$NS" --for=jsonpath='{.status.phase}'=Succeeded --timeout=240s || { kubectl describe pod script-probe -n "$NS"; fail "default script pod image did not run kubectl as the script ServiceAccount"; }
kubectl logs script-probe -n "$NS" | grep -q "namespace/kube-system" || fail "script pod could not list namespaces cluster-wide"
kubectl delete pod script-probe -n "$NS" >/dev/null

step "tentacle.rbac.clusterWide=true restores the previous cluster-wide rules"
upgrade --set tentacle.rbac.clusterWide=true
can yes "$TENTACLE_SA" list secrets -n kube-system
can yes "$TENTACLE_SA" patch pods -n team-a
if kubectl get role "$REL-kubernetes-agent-tentacle" -n "$NS" >/dev/null 2>&1; then fail "tentacle Role should be gone in legacy mode"; fi

step "namespaced script-pod mode: the API server accepts the Roles and scopes them"
upgrade --set scriptPod.rbac.useNamespacedRoles=true --set 'scriptPod.rbac.targetNamespaces={team-a}'
can yes "$SCRIPT_SA" create deployments.apps -n team-a
can yes "$SCRIPT_SA" create secrets -n team-a
can no "$SCRIPT_SA" create deployments.apps -n team-b
can no "$SCRIPT_SA" list secrets -n kube-system
can no "$SCRIPT_SA" create namespaces
# The nfs-watchdog sidecar runs in the release namespace (not in targetNamespaces): it must be able to delete
# pods there, but the script SA must not gain broader power in that namespace.
can yes "$SCRIPT_SA" delete pods -n "$NS"
can yes "$SCRIPT_SA" create events -n "$NS"
can no "$SCRIPT_SA" get secrets -n "$NS"
can no "$SCRIPT_SA" create deployments.apps -n "$NS"
can no "$SCRIPT_SA" '*' '*' --all-namespaces
if kubectl get clusterrole "$REL-kubernetes-agent-script" >/dev/null 2>&1; then fail "script ClusterRole should be gone in namespaced mode"; fi
kubectl get rolebinding "$REL-kubernetes-agent-script" -n team-a >/dev/null || fail "script RoleBinding missing in team-a"

step "back to defaults: the cluster-wide script grant returns"
upgrade --set tentacle.rbac.clusterWide=false
can yes "$SCRIPT_SA" '*' '*' --all-namespaces
can no "$TENTACLE_SA" list secrets -n kube-system

echo; echo "OK: kubernetes-agent chart RBAC verified on a real cluster"
