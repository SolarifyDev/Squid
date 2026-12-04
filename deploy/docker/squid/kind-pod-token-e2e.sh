#!/usr/bin/env bash
# The production server image (Dockerfile.Api target `api`: `dotnet Squid.Api.dll` as PID 1, exactly as the server runs in Kubernetes) started as real
# pods in Kind, so the real kubelet mounts the service-account token with whatever mode and group each pod's securityContext implies. For each shape
# the server's own startup decision (its "Script isolation" log line) must agree with what the operating system says squid-runner can read:
#   default         no securityContext                   token 644            -> isolation on
#   fsgroup         runAsUser 0, fsGroup 2000            token 640 root:2000  -> isolation off; the warning names directory, token, modes, owners, account, fixes
#   fsgroup-runner  runAsUser 0, fsGroup 990             readable through squid-runner's own group -> isolation on (a group grant is no false alarm)
#   no-token        automountServiceAccountToken: false  nothing mounted      -> isolation on
#
# Usage: kind-pod-token-e2e.sh <api image loaded into the current kind cluster>
set -euo pipefail

IMAGE="${1:?usage: kind-pod-token-e2e.sh <api image>}"
NS="squid-pod-token-e2e-$(date +%s)-$RANDOM"
TOKEN=/var/run/secrets/kubernetes.io/serviceaccount/token

log() { echo "[$(date +%H:%M:%S)] $*"; }
k() { kubectl -n "$NS" "$@"; }
fail() {
    echo "FAIL: $*" >&2
    k get pods -o wide >&2 || true
    for p in $(k get pods -o name 2>/dev/null); do echo "---- logs: $p" >&2; k logs "$p" --all-containers --tail 60 >&2 2>/dev/null || true; done
    exit 1
}

cleanup() { kubectl delete namespace "$NS" --wait=false >/dev/null 2>&1 || true; }
trap cleanup EXIT

kubectl create namespace "$NS" >/dev/null

log "database and one Redis per server pod (pods sharing one Redis are one server cluster and would have to share its keys)"
k create deployment pg --image=postgres:16-alpine >/dev/null
k set env deployment/pg POSTGRES_PASSWORD=pod-token-e2e >/dev/null
k expose deployment pg --port 5432 >/dev/null
for shape in default fsgroup fsgroup-runner no-token; do
    k create deployment "redis-$shape" --image=redis:7-alpine >/dev/null
    k expose deployment "redis-$shape" --port 6379 >/dev/null
done
k rollout status deployment/pg --timeout=180s >/dev/null || fail "postgres did not become ready within 180s"
for shape in default fsgroup fsgroup-runner no-token; do
    k rollout status "deployment/redis-$shape" --timeout=180s >/dev/null || fail "redis-$shape did not become ready within 180s"
done

# start_server <name> <pod-level spec fields as JSON members, each followed by a comma, may be empty>
start_server() {
    local name="$1" extra="$2"
    k apply -f - >/dev/null <<EOF
{"apiVersion": "v1", "kind": "Pod", "metadata": {"name": "$name"},
 "spec": {$extra "restartPolicy": "Never",
  "containers": [{"name": "squid", "image": "$IMAGE", "imagePullPolicy": "Never",
   "env": [{"name": "SquidStore__ConnectionString", "value": "Host=pg;Database=squid_${name//-/_};Username=postgres;Password=pod-token-e2e"},
           {"name": "RedisCacheConnectionString", "value": "redis-$name:6379,abortConnect=False"}]}]}}
EOF
}

# Waits for the server's startup decision, then records it and the ground truth next to it.
observe() {
    local name="$1" waited=0
    # The whole log first, then grep: `kubectl logs | grep -m1` under pipefail fails once the log outgrows the pipe buffer (kubectl gets SIGPIPE).
    until LINE="$(grep -m1 'Script isolation' <<< "$(k logs "$name" -c squid 2>/dev/null || true)")"; do
        [[ "$(k get pod "$name" -o jsonpath='{.status.phase}' 2>/dev/null)" == "Failed" ]] && fail "$name: the server stopped before deciding on script isolation"
        (( waited >= 300 )) && fail "$name: no 'Script isolation' log line within 300s (check: kubectl -n $NS logs $name)"
        sleep 3; waited=$((waited + 3))
    done
    PID1="$(k exec "$name" -c squid -- cat /proc/1/comm)"
    if k exec "$name" -c squid -- test -e "$TOKEN"; then
        STAT="$(k exec "$name" -c squid -- stat -L -c '%a %u:%g' "$TOKEN")"
        if k exec "$name" -c squid -- runuser -u squid-runner -- test -r "$TOKEN"; then CAN_READ=yes; else CAN_READ=no; fi
    else
        STAT=none; CAN_READ=none
    fi
    log "  [$name] pid1=$PID1 token=$STAT squid-runner-can-read=$CAN_READ"
    log "  [$name] $LINE"
    [[ "$PID1" == "dotnet" ]] || fail "$name: PID 1 is '$PID1', not dotnet; the test no longer runs the server the way production does"
}

# The invariant every shape must satisfy: isolation is on exactly when squid-runner can read the token (or none is mounted).
assert_consistent() {
    local name="$1"
    if [[ "$CAN_READ" == "no" ]]; then
        grep -q 'Script isolation is OFF' <<< "$LINE" || fail "$name: squid-runner cannot read the token ($STAT) yet isolation is on; Pod Service Account targets would fail. Log: $LINE"
    else
        grep -q 'Script isolation is on' <<< "$LINE" || fail "$name: squid-runner can read the token (or none is mounted) yet isolation is off. Log: $LINE"
    fi
}

start_server default ""
start_server fsgroup '"securityContext": {"runAsUser": 0, "fsGroup": 2000},'
start_server fsgroup-runner '"securityContext": {"runAsUser": 0, "fsGroup": 990},'
start_server no-token '"automountServiceAccountToken": false,'

log "default: no securityContext"
observe default
[[ "$CAN_READ" == "yes" ]] || fail "default: the kubelet mounted the token as $STAT, not readable by squid-runner; expected the Kubernetes default 644"
assert_consistent default

log "fsgroup: runAsUser 0, fsGroup 2000"
observe fsgroup
[[ "$CAN_READ" == "no" ]] || fail "fsgroup: the kubelet left the token readable by squid-runner ($STAT); this shape no longer reproduces the problem, so the test proves nothing"
assert_consistent fsgroup
for expected in "cannot read the pod's service-account token $TOKEN" "$TOKEN: mode ${STAT%% *}, owner uid 0, group gid 2000" "'squid-runner' is uid 990, gid 990" "runAsUser or fsGroup" "automountServiceAccountToken: false"; do
    grep -qF "$expected" <<< "$LINE" || fail "fsgroup: the warning does not say '$expected'. It says: $LINE"
done

log "fsgroup-runner: fsGroup 990, squid-runner's own group"
observe fsgroup-runner
assert_consistent fsgroup-runner

log "no-token: automountServiceAccountToken false"
observe no-token
[[ "$STAT" == "none" ]] || fail "no-token: a token was mounted although automountServiceAccountToken is false"
assert_consistent no-token

log "all pod token shapes passed"
