# Recovering a script pod after node loss

A Runbook can remain pending when the Kubernetes agent cannot verify that the
`script` container stopped. The agent keeps the `squid.io/script-stop-evidence`
finalizer and the isolation lock. The pod monitor warns with the namespace,
pod name, UID, node and ticket. A disconnected node may keep running the
script even if the API shows `Failed`, `NodeLost` or `ContainerStatusUnknown`.

## Check the affected ticket

Use the agent namespace and the full ticket and pod UID from the warning.
Set the context explicitly. The examples use Bash, kubectl and jq.

```bash
context='<cluster context>'
ns='<agent namespace>'
pod='<script pod name>'
ticket='<full ticket ID>'
pod_uid='<original pod UID>'

kubectl --context "$context" -n "$ns" get pods -l "squid.io/ticket-id=$ticket" -o wide
kubectl --context "$context" -n "$ns" get pod "$pod" -o json |
  jq '{name: .metadata.name, uid: .metadata.uid, ticket: .metadata.labels["squid.io/ticket-id"],
       node: .spec.nodeName, deleting: .metadata.deletionTimestamp, finalizers: .metadata.finalizers,
       phase: .status.phase, reason: .status.reason,
       script: [.status.containerStatuses[]? | select(.name == "script") | .state]}'
```

Stop if the identifiers differ or multiple pods match. Check node health with
`kubectl --context "$context" get node <node-name>`. Restore connectivity if
possible and let the agent retry. When the original script container reports
a real exit, the agent can retire the pod itself.

## When the node cannot recover

1. Keep the affected work paused. Avoid starting a replacement Runbook.
   Request cancellation in Squid if needed. Verify that the pod has a
   deletion timestamp. If deletion has not started, check the agent and its
   Kubernetes permissions before proceeding.
2. **Independently verify that the original script has stopped and cannot
   resume.** For example, confirm the exact node instance has been powered
   off or destroyed through the infrastructure provider and prevent it from
   restarting with the old workload. Record the evidence and the pod UID.
   A cordon, network isolation, elapsed time or an accepted delete request
   cannot establish that the process exited. If evidence is unavailable,
   keep the finalizer and escalate to the cluster operator.
3. Only after these checks, remove the Squid finalizer from that one
   terminating pod. This can release queued scripts. The patch checks the
   original UID, ticket, resource version and finalizer value. It preserves
   every other finalizer.

```bash
(
  set -euo pipefail
  patch=$(kubectl --context "$context" -n "$ns" get pod "$pod" -o json |
    jq -ec --arg uid "$pod_uid" --arg ticket "$ticket" --arg ns "$ns" --arg pod "$pod" '
      .metadata as $m |
      "squid.io/script-stop-evidence" as $f |
      (($m.finalizers // []) | index($f)) as $i |
      select($m.namespace == $ns and $m.name == $pod and $m.uid == $uid
        and $m.labels["squid.io/ticket-id"] == $ticket
        and $m.deletionTimestamp != null and $m.resourceVersion != null and $i != null) |
      ("/metadata/finalizers/" + ($i | tostring)) as $path |
      [{op:"test",path:"/metadata/uid",value:$uid},
       {op:"test",path:"/metadata/resourceVersion",value:$m.resourceVersion},
       {op:"test",path:"/metadata/labels/squid.io~1ticket-id",value:$ticket},
       {op:"test",path:$path,value:$f},
       {op:"remove",path:$path}]')
  kubectl --context "$context" -n "$ns" patch pod "$pod" --type=json --patch "$patch"
)
```

If the checks fail or the resource changes, inspect the pod again. Never
clear the entire finalizer list or force-delete a pod to bypass this check.

## Verify recovery

Repeat the ticket lookup. If another finalizer remains, contact its owner.
Once the pod is absent, the agent checks for the original exit event and
retries the stop. Its default missing-pod grace period is 30 seconds from
the first observed absence. A pod still visible with `NodeLost` stays protected.

Check the agent and server task logs for cancellation reconciliation and
confirm the isolation lock is released before retrying the Runbook. Review
any partial effects the old script may have left. If it stays pending, retain
the ticket, UID, node evidence and logs for investigation. Leave the agent
workspace, stop records and server leases intact.
