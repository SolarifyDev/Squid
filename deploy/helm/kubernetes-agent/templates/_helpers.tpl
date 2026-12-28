{{/*
Expand the name of the chart.
*/}}
{{- define "kubernetes-agent.name" -}}
{{- default .Chart.Name .Values.nameOverride | trunc 63 | trimSuffix "-" }}
{{- end }}

{{/*
Create a default fully qualified app name.
*/}}
{{- define "kubernetes-agent.fullname" -}}
{{- if .Values.fullnameOverride }}
{{- .Values.fullnameOverride | trunc 63 | trimSuffix "-" }}
{{- else }}
{{- $name := default .Chart.Name .Values.nameOverride }}
{{- if contains $name .Release.Name }}
{{- .Release.Name | trunc 63 | trimSuffix "-" }}
{{- else }}
{{- printf "%s-%s" .Release.Name $name | trunc 63 | trimSuffix "-" }}
{{- end }}
{{- end }}
{{- end }}

{{/*
Common labels
*/}}
{{- define "kubernetes-agent.labels" -}}
helm.sh/chart: {{ include "kubernetes-agent.name" . }}-{{ .Chart.Version | replace "+" "_" }}
{{ include "kubernetes-agent.selectorLabels" . }}
app.kubernetes.io/version: {{ .Chart.AppVersion | quote }}
app.kubernetes.io/managed-by: {{ .Release.Service }}
{{- end }}

{{/*
Selector labels
*/}}
{{- define "kubernetes-agent.selectorLabels" -}}
app.kubernetes.io/name: {{ include "kubernetes-agent.name" . }}
app.kubernetes.io/instance: {{ .Release.Name }}
{{- end }}

{{/*
Tentacle service account name
*/}}
{{- define "kubernetes-agent.tentacle-sa-name" -}}
{{- printf "%s-tentacle" (include "kubernetes-agent.fullname" .) -}}
{{- end }}

{{/*
Script pod service account name
*/}}
{{- define "kubernetes-agent.script-sa-name" -}}
{{- if .Values.scriptPod.serviceAccount }}
{{- .Values.scriptPod.serviceAccount }}
{{- else }}
{{- printf "%s-script" (include "kubernetes-agent.fullname" .) -}}
{{- end }}
{{- end }}

{{/*
PVC name
*/}}
{{- define "kubernetes-agent.pvc-name" -}}
{{- printf "%s-workspace" (include "kubernetes-agent.fullname" .) -}}
{{- end }}

{{/*
Storage mode detection — Custom PVC (storageClassName or volumeName set)
*/}}
{{- define "kubernetes-agent.useCustomPvc" -}}
{{- if or .Values.workspace.storageClassName .Values.workspace.volumeName -}}true{{- end -}}
{{- end -}}

{{/*
Storage mode detection — Built-in NFS (default: no custom PVC, no external NFS server)
*/}}
{{- define "kubernetes-agent.useBuiltinNfs" -}}
{{- if and (not (include "kubernetes-agent.useCustomPvc" .)) (not .Values.workspace.nfs.server) -}}true{{- end -}}
{{- end -}}

{{/*
Storage mode detection — External NFS (user-provided NFS server)
*/}}
{{- define "kubernetes-agent.useExternalNfs" -}}
{{- if and (not (include "kubernetes-agent.useCustomPvc" .)) .Values.workspace.nfs.server -}}true{{- end -}}
{{- end -}}

{{/*
Tentacle pod rules that act on namespaced resources. Every one of them targets the release namespace only:
script pods, their secrets/configmaps, the pod disruption budget, events and the pod-log reads all use
Kubernetes__TentacleNamespace (the pod's own namespace). Shared by the Role (default) and by the legacy
cluster-wide ClusterRole (tentacle.rbac.clusterWide=true) so both grant exactly the same verbs.
*/}}
{{- define "kubernetes-agent.tentacle-namespaced-rules" -}}
- apiGroups: [""]
  resources: ["pods"]
  verbs: ["create", "get", "list", "watch", "delete", "patch"]
- apiGroups: [""]
  resources: ["pods/log"]
  verbs: ["get"]
- apiGroups: [""]
  resources: ["pods/status"]
  verbs: ["get"]
- apiGroups: [""]
  resources: ["events"]
  verbs: ["list", "watch"]
- apiGroups: [""]
  resources: ["secrets"]
  verbs: ["create", "get", "list", "update", "delete"]
- apiGroups: [""]
  resources: ["configmaps"]
  verbs: ["create", "get", "list", "update", "delete"]
- apiGroups: ["policy"]
  resources: ["poddisruptionbudgets"]
  verbs: ["get", "create"]
{{- end -}}

{{/*
Namespaces the namespaced script-pod Roles are created in: targetNamespaces, de-duplicated, or the release
namespace when none are given. Returned as JSON (include can only return strings).
*/}}
{{- define "kubernetes-agent.script-role-namespaces" -}}
{{- $namespaces := .Values.scriptPod.rbac.targetNamespaces | default list | uniq -}}
{{- if not $namespaces }}{{- $namespaces = list .Release.Namespace }}{{- end -}}
{{- toJson $namespaces -}}
{{- end -}}

{{/*
Script-pod rules for a namespaced Role. A Role cannot carry nonResourceURLs rules (the API server rejects the
whole Role), and the default rule set has one for the cluster-wide ClusterRole, so they are dropped here.
*/}}
{{- define "kubernetes-agent.script-role-rules" -}}
{{- $rules := list -}}
{{- range .Values.scriptPod.rbac.clusterRole.rules -}}
{{- if not (hasKey . "nonResourceURLs") }}{{- $rules = append $rules . -}}{{- end -}}
{{- end -}}
{{- toYaml $rules -}}
{{- end -}}

{{/*
"true" when the Tentacle keeps its legacy cluster-wide RBAC. dig keeps the chart rendering for an upgrade
whose values predate tentacle.rbac (e.g. helm upgrade --reuse-values from an old release).
*/}}
{{- define "kubernetes-agent.tentacle-cluster-wide" -}}
{{- if dig "rbac" "clusterWide" false .Values.tentacle -}}true{{- end -}}
{{- end -}}
