#!/usr/bin/env bash
# A complete KubernetesApi deployment run by the production server image (Dockerfile.Api target `api`: `dotnet Squid.Api.dll` as PID 1, no securityContext,
# exactly as the server runs in Kubernetes) against the Kind cluster it runs in, driven only through the HTTP API, with server-local scripts running as the
# unprivileged squid-runner (the default). The tools starting as squid-runner is proven elsewhere; this proves a real deployment works end to end as that user:
#   1. Run Script (bash)    prints the user and HOME, runs kubectl against the target, sets an output variable
#   2. Deploy raw YAML      creates a ConfigMap in a namespace that does not exist yet (the namespace auto-create preamble), its data from step 1's output variable
#   3. Run Script (helm)    `helm create`, `helm upgrade --install` against the target (helm's cache and config live under the runner's HOME)
# The task must end Success, its log must show RUNNER=squid-runner, the cluster must hold the namespace, the ConfigMap and the helm release, and deploying the
# same release again must succeed too.
#
# Usage: kind-runner-deploy-e2e.sh <api image loaded into the current kind cluster>
set -euo pipefail

IMAGE="${1:?usage: kind-runner-deploy-e2e.sh <api image>}"
SUFFIX="$(date +%s)-$RANDOM"
NS="squid-runner-e2e-$SUFFIX"
TARGET_NS="runner-e2e-target-$SUFFIX"
BINDING="squid-runner-e2e-admin-$SUFFIX"
ADMIN_USER="admin"
ADMIN_PASSWORD="$(head -c 24 /dev/urandom | base64 | tr -dc 'A-Za-z0-9')Aa1!"
MASTER_KEY="$(head -c 32 /dev/urandom | base64)"
OUTPUT_VALUE="from-step-one-$RANDOM"
SPACE_ID=1
TASK_TIMEOUT=300

log() { echo "[$(date +%H:%M:%S)] $*"; }
k() { kubectl -n "$NS" "$@"; }
mask() { sed "s/$ADMIN_PASSWORD/***/g"; }

fail() {
    echo "FAIL: $*" | mask >&2
    k get pods -o wide >&2 || true
    for p in $(k get pods -o name 2>/dev/null); do echo "---- logs: $p" >&2; k logs "$p" --all-containers --tail 60 2>/dev/null | grep -v '^   at ' | mask >&2 || true; done
    exit 1
}

PORT_FORWARD_PID=""
RESPONSE_FILE="$(mktemp)"
cleanup() {
    rm -f "$RESPONSE_FILE"
    if [[ -n "$PORT_FORWARD_PID" ]]; then kill "$PORT_FORWARD_PID" >/dev/null 2>&1 || true; wait "$PORT_FORWARD_PID" 2>/dev/null || true; fi
    kubectl delete namespace "$NS" "$TARGET_NS" --wait=false >/dev/null 2>&1 || true
    kubectl delete clusterrolebinding "$BINDING" >/dev/null 2>&1 || true
}
trap cleanup EXIT

free_port() { python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1",0)); print(s.getsockname()[1]); s.close()'; }

# ---- The server and its database -------------------------------------------------------------------------------------------------------------------------

kubectl create namespace "$NS" >/dev/null

log "database, Redis and one server pod (no securityContext, admin bootstrapped through configuration)"
k create deployment pg --image=postgres:16-alpine >/dev/null
k set env deployment/pg POSTGRES_PASSWORD=runner-e2e >/dev/null
k expose deployment pg --port 5432 >/dev/null
k create deployment redis --image=redis:7-alpine >/dev/null
k expose deployment redis --port 6379 >/dev/null
k rollout status deployment/pg --timeout=180s >/dev/null || fail "postgres did not become ready within 180s (check: kubectl -n $NS describe pod -l app=pg)"
k rollout status deployment/redis --timeout=180s >/dev/null || fail "redis did not become ready within 180s (check: kubectl -n $NS describe pod -l app=redis)"

# A started container is Ready (no probe), but initdb has not finished: the server would fail its first connection and, restartPolicy Never, stay dead.
waited=0
until k exec deployment/pg -- pg_isready -U postgres >/dev/null 2>&1; do
    (( waited >= 120 )) && fail "postgres did not accept connections within 120s (check: kubectl -n $NS logs deployment/pg)"
    sleep 2; waited=$((waited + 2))
done

k apply -f - >/dev/null <<EOF
{"apiVersion": "v1", "kind": "Pod", "metadata": {"name": "squid", "labels": {"app": "squid"}},
 "spec": {"restartPolicy": "Never",
  "containers": [{"name": "squid", "image": "$IMAGE", "imagePullPolicy": "IfNotPresent", "ports": [{"containerPort": 8080}],
   "env": [{"name": "SquidStore__ConnectionString", "value": "Host=pg;Database=squid_runner_e2e;Username=postgres;Password=runner-e2e"},
           {"name": "RedisCacheConnectionString", "value": "redis:6379,abortConnect=False"},
           {"name": "Security__VariableEncryption__MasterKey", "value": "$MASTER_KEY"},
           {"name": "Bootstrap__Admin__UserName", "value": "$ADMIN_USER"},
           {"name": "Bootstrap__Admin__Password", "value": "$ADMIN_PASSWORD"}]}]}}
EOF

# The Squid process must be PID 1 and a real deployment must start from a pod that was never given a securityContext.
k wait --for=condition=Ready pod/squid --timeout=240s >/dev/null 2>&1 || true

# ---- The cluster the deployment targets: a service account that may manage the test namespace, with a long-lived token ----------------------------------

log "service account and token Secret for the deployment target"
k create serviceaccount squid-deployer >/dev/null
kubectl create clusterrolebinding "$BINDING" --clusterrole=cluster-admin --serviceaccount="$NS:squid-deployer" >/dev/null
k apply -f - >/dev/null <<EOF
apiVersion: v1
kind: Secret
metadata:
  name: squid-deployer-token
  annotations: {kubernetes.io/service-account.name: squid-deployer}
type: kubernetes.io/service-account-token
EOF

SA_TOKEN=""
waited=0
until SA_TOKEN="$(k get secret squid-deployer-token -o jsonpath='{.data.token}' 2>/dev/null | base64 -d 2>/dev/null)" && [[ -n "$SA_TOKEN" ]]; do
    (( waited >= 60 )) && fail "the token controller did not fill secret squid-deployer-token within 60s (check: kubectl -n $NS get secret squid-deployer-token -o yaml)"
    sleep 2; waited=$((waited + 2))
done

# ---- Reach the server ------------------------------------------------------------------------------------------------------------------------------------

LOCAL_PORT="$(free_port)"
BASE="http://127.0.0.1:$LOCAL_PORT"

log "waiting for the server to answer (port-forward 127.0.0.1:$LOCAL_PORT)"
k port-forward pod/squid "$LOCAL_PORT:8080" >/dev/null 2>&1 &
PORT_FORWARD_PID=$!

waited=0
until [[ "$(curl -s -o /dev/null -w '%{http_code}' "$BASE/api/setup/status" 2>/dev/null || true)" == "200" ]]; do
    [[ "$(k get pod squid -o jsonpath='{.status.phase}' 2>/dev/null)" == "Failed" ]] && fail "the server stopped before it answered"
    kill -0 "$PORT_FORWARD_PID" 2>/dev/null || { k port-forward pod/squid "$LOCAL_PORT:8080" >/dev/null 2>&1 & PORT_FORWARD_PID=$!; }
    (( waited >= 300 )) && fail "the server did not answer GET $BASE/api/setup/status within 300s (check: kubectl -n $NS logs squid)"
    sleep 3; waited=$((waited + 3))
done

PID1="$(k exec squid -c squid -- cat /proc/1/comm)"
[[ "$PID1" == "dotnet" ]] || fail "PID 1 is '$PID1', not dotnet; the test no longer runs the server the way production does"

# ---- Driving the API -------------------------------------------------------------------------------------------------------------------------------------

JWT=""
RESPONSE=""

# api <METHOD> <path> [json body]: the answer body is left in RESPONSE; any status outside 2xx, or an envelope whose code is not 2xx, fails with the answer printed.
api() {
    local method="$1" path="$2" body="${3:-}" status
    local args=(-sS -X "$method" -o "$RESPONSE_FILE" -w '%{http_code}' "$BASE$path" -H 'Content-Type: application/json' -H "X-Space-Id: $SPACE_ID")
    [[ -n "$JWT" ]] && args+=(-H "Authorization: Bearer $JWT")
    [[ -n "$body" ]] && args+=(-d "$body")
    status="$(curl "${args[@]}")" || fail "$method $path: the request did not complete (is the port-forward alive?)"
    RESPONSE="$(cat "$RESPONSE_FILE")"
    [[ "$status" =~ ^2 ]] || fail "$method $path answered HTTP $status: $(mask <<< "$RESPONSE")"
    local code
    code="$(jq -r '.code // 200' <<< "$RESPONSE" 2>/dev/null || echo 200)"
    [[ "$code" =~ ^2 ]] || fail "$method $path answered an envelope with code $code: $(mask <<< "$RESPONSE")"
}

# field <jq filter>: a field of the last answer, failing with the answer printed when it is absent.
field() {
    local value
    value="$(jq -r "$1 // empty" <<< "$RESPONSE")"
    [[ -n "$value" ]] || fail "the answer has no $1: $(mask <<< "$RESPONSE")"
    echo "$value"
}

log "signing in as the bootstrapped administrator"
waited=0
until RESPONSE="$(curl -sS -X POST "$BASE/auth/login" -H 'Content-Type: application/json' -d "$(jq -n --arg u "$ADMIN_USER" --arg p "$ADMIN_PASSWORD" '{userName:$u,password:$p}')" 2>/dev/null)" && [[ "$RESPONSE" == *'"accessToken"'* ]]; do
    (( waited >= 120 )) && fail "sign-in as $ADMIN_USER did not succeed within 120s; last answer: $(mask <<< "$RESPONSE") (check: kubectl -n $NS logs squid | grep -i bootstrap)"
    sleep 3; waited=$((waited + 3))
done
JWT="$(jq -r '.data.accessToken // .accessToken' <<< "$RESPONSE")"

log "environment, token account, KubernetesApi target"
api POST /api/v2/environments "$(jq -n --arg n "runner-e2e-env-$SUFFIX" --argjson s "$SPACE_ID" '{spaceId:$s,name:$n,slug:$n,description:"runner e2e"}')"
ENV_ID="$(field '.data.environment.id // .data.id')"

api POST /api/v2/deployment-accounts "$(jq -n --arg n "runner-e2e-account-$SUFFIX" --arg t "$SA_TOKEN" --argjson s "$SPACE_ID" '{spaceId:$s,name:$n,accountType:3,credentials:{token:$t}}')"
ACCOUNT_ID="$(field '.data.deploymentAccount.id')"

ROLE="runner-e2e-$SUFFIX"
api POST /api/v2/machines/registrations/kubernetes-api "$(jq -n --arg n "runner-e2e-target-$SUFFIX" --arg r "$ROLE" --argjson e "$ENV_ID" --argjson a "$ACCOUNT_ID" --argjson s "$SPACE_ID" \
    '{spaceId:$s,machineName:$n,roles:[$r],environmentIds:[$e],clusterUrl:"https://kubernetes.default.svc",namespace:"default",skipTlsVerification:true,resourceReferences:[{type:1,resourceId:$a}]}')"
MACHINE_ID="$(field '.data.machineId')"
log "  environment=$ENV_ID account=$ACCOUNT_ID machine=$MACHINE_ID role=$ROLE"

log "lifecycle, project group, project"
api POST /api/v2/lifecycles "$(jq -n --arg n "runner-e2e-lifecycle-$SUFFIX" --argjson e "$ENV_ID" --argjson s "$SPACE_ID" \
    '{lifecyclePhase:{lifecycle:{name:$n,slug:$n,spaceId:$s,releaseRetentionKeepForever:true,tentacleRetentionKeepForever:true},phases:[{name:"all",sortOrder:1,optionalDeploymentTargetIds:[$e]}]}}')"
LIFECYCLE_ID="$(field '.data.lifecyclePhase.lifecycle.id // .data.lifecyclePhase.id // .data.id')"

api POST /api/v2/project-groups "$(jq -n --arg n "runner-e2e-group-$SUFFIX" --argjson s "$SPACE_ID" '{projectGroup:{name:$n,slug:$n,description:"runner e2e",spaceId:$s}}')"
GROUP_ID="$(field '.data.id')"

api POST /api/v2/projects "$(jq -n --arg n "runner-e2e-project-$SUFFIX" --argjson g "$GROUP_ID" --argjson l "$LIFECYCLE_ID" --argjson s "$SPACE_ID" '{project:{name:$n,slug:$n,projectGroupId:$g,lifecycleId:$l,json:"{}",spaceId:$s}}')"
PROJECT_ID="$(field '.data.id')"
PROCESS_ID="$(field '.data.deploymentProcessId')"

api GET "/api/v2/channels?projectId=$PROJECT_ID"
CHANNEL_ID="$(field '.data.items[0].id')"
log "  lifecycle=$LIFECYCLE_ID project=$PROJECT_ID process=$PROCESS_ID channel=$CHANNEL_ID"

# ---- The deployment process: three steps run on the target --------------------------------------------------------------------------------------------------

# add_step <name> <action type> <jq object of action properties>
add_step() {
    local name="$1" type="$2" props="$3"
    api POST "/api/v2/deployment-processes/$PROCESS_ID/steps" "$(jq -n --arg n "$name" --arg t "$type" --arg r "$ROLE" --argjson p "$props" --argjson s "$SPACE_ID" --argjson pid "$PROCESS_ID" \
        '{spaceId:$s,processId:$pid,step:{name:$n,stepType:"Action",condition:"Success",startTrigger:"StartAfterPrevious",packageRequirement:"LetSquidDecide",isRequired:true,
          properties:[{propertyName:"Squid.Action.TargetRoles",propertyValue:$r}],
          actions:[{name:$n,actionType:$t,isRequired:true,properties:($p | to_entries | map({propertyName:.key,propertyValue:.value}))}]}}')"
}

# set_squidvariable is one of the runtime helpers the renderer puts in front of every Run Script step.
PROBE_SCRIPT="echo \"RUNNER=\$(id -un)\"
echo \"HOME=\$HOME\"
kubectl get ns
set_squidvariable Greeting '$OUTPUT_VALUE'"

CONFIGMAP_YAML="apiVersion: v1
kind: ConfigMap
metadata:
  name: runner-e2e
data:
  greeting: \"#{Squid.Action[Probe].Output.Greeting}\""

HELM_SCRIPT='echo "RUNNER=$(id -un)"
echo "HOME=$HOME"
work="$(mktemp -d)"
cd "$work"
helm create demo
helm upgrade --install demo ./demo -n '"$TARGET_NS"' --set replicaCount=0 --wait=false'

log "deployment process: Probe (bash), ConfigMap (raw YAML into a new namespace), Helm"
add_step Probe Squid.Script "$(jq -n --arg b "$PROBE_SCRIPT" '{"Squid.Action.Script.ScriptBody":$b,"Squid.Action.Script.Syntax":"Bash"}')"
add_step ConfigMap Squid.KubernetesDeployRawYaml "$(jq -n --arg y "$CONFIGMAP_YAML" --arg n "$TARGET_NS" '{"Squid.Action.KubernetesYaml.InlineYaml":$y,"Squid.Action.KubernetesContainers.Namespace":$n}')"
add_step Helm Squid.Script "$(jq -n --arg b "$HELM_SCRIPT" '{"Squid.Action.Script.ScriptBody":$b,"Squid.Action.Script.Syntax":"Bash"}')"

api POST /api/v2/releases "$(jq -n --arg v "1.0.$RANDOM" --argjson c "$CHANNEL_ID" --argjson p "$PROJECT_ID" --argjson s "$SPACE_ID" '{spaceId:$s,version:$v,channelId:$c,projectId:$p}')"
RELEASE_ID="$(field '.data.id')"

# ---- Deploy, wait, assert --------------------------------------------------------------------------------------------------------------------------------

TASK_STATE=""

# deploy_and_wait <label>: creates a deployment of the release and waits for its task to leave the running states.
deploy_and_wait() {
    local label="$1" waited=0
    log "$label: deploying release $RELEASE_ID"
    api POST /api/v2/deployments "$(jq -n --argjson r "$RELEASE_ID" --argjson e "$ENV_ID" --argjson s "$SPACE_ID" '{spaceId:$s,releaseId:$r,environmentId:$e}')"
    TASK_ID="$(field '.data.taskId')"

    while true; do
        api GET "/api/v2/tasks/$TASK_ID"
        TASK_STATE="$(field '.data.task.state // .data.state')"
        case "$TASK_STATE" in Success|Failed|Canceled|Cancelled|TimedOut) break ;; esac
        (( waited >= TASK_TIMEOUT )) && fail "$label: task $TASK_ID still '$TASK_STATE' after ${TASK_TIMEOUT}s (check: GET $BASE/api/v2/tasks/$TASK_ID/logs, kubectl -n $NS logs squid)"
        sleep 3; waited=$((waited + 3))
    done

    api GET "/api/v2/tasks/$TASK_ID/logs?take=5000"
    TASK_LOG="$(jq -r '.data.items[] | .messageText + (if .detail then "\n" + .detail else "" end)' <<< "$RESPONSE")"
    [[ "$TASK_STATE" == "Success" ]] || fail "$label: task $TASK_ID ended $TASK_STATE. Task log: $TASK_LOG"
    log "$label: task $TASK_ID state=$TASK_STATE"
}

deploy_and_wait "first deployment"

# ---- Assertions ------------------------------------------------------------------------------------------------------------------------------------------

assert_log_has() { grep -qF -- "$1" <<< "$TASK_LOG" || fail "the task log has no '$1': the scripts did not run as squid-runner, or a step did not do its work. Task log: $TASK_LOG"; }

assert_deployed() {
    local label="$1" value="" helm_release="" waited=0

    grep -qx 'RUNNER=squid-runner' <<< "$TASK_LOG" || fail "$label: server-local scripts did not run as squid-runner; the task log says '$(grep -m1 '^RUNNER=' <<< "$TASK_LOG" || echo 'no RUNNER= line at all')' (check the server's 'Script isolation' log line: kubectl -n $NS logs squid)"
    assert_log_has "HOME=/home/squid-runner"
    [[ "$(grep -c '^RUNNER=squid-runner$' <<< "$TASK_LOG")" == "2" ]] || fail "$label: expected RUNNER=squid-runner from both script steps, got: $(grep '^RUNNER=' <<< "$TASK_LOG" || echo none)"

    kubectl get namespace "$TARGET_NS" >/dev/null 2>&1 || fail "$label: namespace $TARGET_NS does not exist (the namespace auto-create preamble did not run; check: kubectl get ns)"

    value="$(kubectl -n "$TARGET_NS" get configmap runner-e2e -o jsonpath='{.data.greeting}' 2>/dev/null || true)"
    [[ "$value" == "$OUTPUT_VALUE" ]] || fail "$label: ConfigMap runner-e2e in $TARGET_NS holds greeting='$value', expected '$OUTPUT_VALUE' from the Probe step's output variable (check: kubectl -n $TARGET_NS get configmap runner-e2e -o yaml)"

    # Read it whole first: `kubectl | grep -q` under pipefail fails once kubectl gets SIGPIPE.
    helm_release="$(kubectl -n "$TARGET_NS" get secret -l owner=helm,name=demo -o name 2>/dev/null || true)"
    [[ -n "$helm_release" ]] || fail "$label: no helm release secret for 'demo' in $TARGET_NS (check: kubectl -n $TARGET_NS get secret -l owner=helm)"

    log "$label: RUNNER=squid-runner, namespace, ConfigMap greeting=$value, helm release demo all verified"
}

assert_deployed "first deployment"

# Read the whole log first: `kubectl logs | grep -q` under pipefail fails once kubectl gets SIGPIPE.
SERVER_LOG="$(k logs squid -c squid 2>/dev/null || true)"
grep -q 'Script isolation is on' <<< "$SERVER_LOG" || fail "the server log does not say 'Script isolation is on'; scripts ran as the server's own account. Log lines about it: $(grep 'Script isolation' <<< "$SERVER_LOG" || echo none)"
log "server: $(grep -m1 'Script isolation' <<< "$SERVER_LOG")"

# The same release again: every step must be idempotent. The ConfigMap is removed first, so finding it again proves the second run did the work.
kubectl -n "$TARGET_NS" delete configmap runner-e2e >/dev/null || fail "could not delete ConfigMap runner-e2e in $TARGET_NS before the second deployment"
deploy_and_wait "second deployment"
assert_deployed "second deployment"

log "full KubernetesApi deployment as squid-runner passed"
