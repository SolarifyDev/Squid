#!/usr/bin/env bash
# The server image as a real Kubernetes pod (Kind), so the real kubelet mounts the service-account token with whatever mode and group the pod's
# securityContext implies. For each pod shape the server's own decision (ScriptRunnerUser.Detect, via pod-token-check.csx) must agree with what the
# operating system says squid-runner can read:
#   default             no securityContext                 token 644            -> isolation on
#   fsgroup             runAsUser 0, fsGroup 2000          token 640 root:2000  -> isolation off, not retried, the warning names file, mode, owner, account, fix
#   fsgroup-runner      runAsUser 0, fsGroup 990           token readable by squid-runner's own group -> isolation on (a group grant is not a false alarm)
#   no-token            automountServiceAccountToken false nothing mounted      -> isolation on
#
# Usage: kind-pod-token-e2e.sh <image loaded into the current kind cluster>
set -euo pipefail

IMAGE="${1:?usage: kind-pod-token-e2e.sh <image>}"
NS="squid-pod-token-e2e-$(date +%s)-$RANDOM"
HERE="$(cd "$(dirname "$0")" && pwd)"

log() { echo "[$(date +%H:%M:%S)] $*"; }
fail() { echo "FAIL: $*" >&2; kubectl -n "$NS" get pods -o wide >&2 || true; exit 1; }

cleanup() { kubectl delete namespace "$NS" --wait=false >/dev/null 2>&1 || true; }
trap cleanup EXIT

kubectl create namespace "$NS" >/dev/null
kubectl -n "$NS" create configmap pod-token-check --from-file=pod-token-check.csx="$HERE/pod-token-check.csx" >/dev/null

# run_pod <name> <pod-level spec fields as YAML, indented 2 spaces, may be empty>
run_pod() {
    local name="$1" extra="$2"
    kubectl -n "$NS" apply -f - >/dev/null <<EOF
apiVersion: v1
kind: Pod
metadata:
  name: $name
spec:
  restartPolicy: Never
$extra
  containers:
    - name: check
      image: $IMAGE
      imagePullPolicy: Never
      command: ["dotnet-script", "/check/pod-token-check.csx"]
      volumeMounts:
        - { name: check, mountPath: /check }
  volumes:
    - name: check
      configMap: { name: pod-token-check }
EOF
    local phase="" waited=0
    until [[ "$phase" == "Succeeded" || "$phase" == "Failed" ]]; do
        (( waited >= 300 )) && fail "$name did not finish within 300s (check: kubectl -n $NS describe pod $name; kubectl -n $NS logs $name)"
        sleep 3; waited=$((waited + 3))
        phase="$(kubectl -n "$NS" get pod "$name" -o jsonpath='{.status.phase}' 2>/dev/null || true)"
    done
    OUT="$(kubectl -n "$NS" logs "$name")"
    [[ "$phase" == "Succeeded" ]] || fail "$name: the check itself failed. Output: $OUT"
    echo "$OUT" | grep '^RESULT' | sed "s/^/  [$name] /"
}

result() { grep -m1 "^RESULT $1=" <<< "$OUT" | sed "s/^RESULT $1=//"; }

# The invariant every shape must satisfy: isolation is on exactly when squid-runner can read the token (or there is none).
assert_consistent() {
    local name="$1" can_read isolation
    can_read="$(result runner-can-read)"; isolation="$(result isolation)"
    if [[ "$can_read" == "no" ]]; then
        [[ "$isolation" == "off" ]] || fail "$name: squid-runner cannot read the token (stat $(result token-stat)) yet isolation is on; Pod Service Account targets would fail. Reason: $(result reason)"
    else
        [[ "$isolation" == "on" ]] || fail "$name: squid-runner can read the token (or none is mounted) yet isolation is off. Reason: $(result reason)"
    fi
}

log "default: no securityContext"
run_pod default ""
[[ "$(result token-mounted)" == "yes" ]] || fail "default: no token mounted; the cluster does not automount service-account tokens, so this test proves nothing"
[[ "$(result runner-can-read)" == "yes" ]] || fail "default: the kubelet mounted the token as $(result token-stat), not world-readable; expected the Kubernetes default 644"
assert_consistent default

log "fsgroup: runAsUser 0, fsGroup 2000"
run_pod fsgroup "  securityContext: { runAsUser: 0, fsGroup: 2000 }"
[[ "$(result runner-can-read)" == "no" ]] || fail "fsgroup: the kubelet left the token readable by squid-runner ($(result token-stat)); this shape no longer reproduces the problem, so the test proves nothing"
assert_consistent fsgroup
[[ "$(result retry)" == "no" ]] || fail "fsgroup: an unreadable token is retried every minute (the securityContext cannot change while the pod runs, so each retry only repeats the warning)"
reason="$(result reason)"
for expected in "cannot read the pod's service-account token /var/run/secrets/kubernetes.io/serviceaccount/token" "/var/run/secrets/kubernetes.io/serviceaccount/token: mode $(result token-stat | cut -d' ' -f1), owner uid 0, group gid 2000" "'squid-runner' is uid 990, gid 990" "runAsUser or fsGroup" "automountServiceAccountToken: false"; do
    grep -qF "$expected" <<< "$reason" || fail "fsgroup: the warning does not say '$expected'. It says: $reason"
done

log "fsgroup-runner: fsGroup 990, squid-runner's own group"
run_pod fsgroup-runner "  securityContext: { runAsUser: 0, fsGroup: 990 }"
assert_consistent fsgroup-runner

log "no-token: automountServiceAccountToken false"
run_pod no-token "  automountServiceAccountToken: false"
[[ "$(result token-mounted)" == "no" ]] || fail "no-token: a token was mounted although automountServiceAccountToken is false"
assert_consistent no-token

log "all pod token shapes passed"
