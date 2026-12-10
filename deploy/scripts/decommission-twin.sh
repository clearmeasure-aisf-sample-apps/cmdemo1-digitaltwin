#!/usr/bin/env bash
# Decommissions the digital twin (owner's decision, Jeffrey Palermo, Dec 9 2026: "Deprecate twin application. Remove from
# all environments"). Run by the Decommission twin workflow (decommission-twin.yml), never by hand.
#
#   decommission-twin.sh <tdd|uat|staging|prod>   one instance: its Octopus subscription, its Event Grid subscription on
#                                                 each resource group's system topic, its GitHub repository hooks, its
#                                                 container app and its database
#   decommission-twin.sh shared                   what the instances shared, once every instance is gone: the Event Grid
#                                                 system topics, the Azure SQL server, Service Bus, storage account, Key
#                                                 Vault, Container Apps environment, the SQL diagnostics job and the log
#                                                 workspace
#
# Only resources whose name contains "twin" are ever deleted, and only in the system's two resource groups. Idempotent: a
# missing resource is skipped. The Key Vault is deleted, not purged: it stays recoverable until its soft-delete period ends.
# Expects an Azure CLI session (azure-login.sh). Secrets come from the environment and are never echoed.
set -euo pipefail

WHICH="${1:?usage: decommission-twin.sh tdd|uat|staging|prod|shared}"
: "${GH_PAT:?}" "${OCTOPUS_URL:?}" "${OCTOPUS_API_KEY:?}"
export AZURE_CORE_ONLY_SHOW_ERRORS=true

SLUG="${TWIN_SYSTEM_SLUG:-cmdemo1}"
GITHUB_ORG="${TWIN_GITHUB_ORG:-clearmeasure-aisf-sample-apps}"
OCTO_BASE="${OCTOPUS_URL%/}"
OCTO_SPACE="${TWIN_OCTOPUS_SPACE:-Spaces-355}"
RG="${TWIN_RESOURCE_GROUP:-rg-${SLUG}-nonprod}"
RESOURCE_GROUPS="${TWIN_RESOURCE_GROUPS:-rg-${SLUG}-nonprod rg-${SLUG}-prod}"

octo() { curl -fsSL -H "X-Octopus-ApiKey: ${OCTOPUS_API_KEY}" "$@"; }

# A twin deployment that is queued or running would recreate what is deleted here: cancel it and wait until it is over.
stop_octopus_twin_tasks() {
  local ids deadline=$(( $(date +%s) + 900 ))
  while :; do
    ids=$(octo "${OCTO_BASE}/api/tasks?spaces=${OCTO_SPACE}&states=Queued&states=Executing&states=Cancelling&take=200" \
      | jq -r '.Items[] | select((.Description // "") | test("digitaltwin")) | .Id' || true)
    [ -z "$ids" ] && { echo "No unfinished Octopus task of the twin"; return 0; }
    for id in $ids; do
      echo "Cancelling Octopus task ${id}"
      curl -fsS -o /dev/null -X POST -H "X-Octopus-ApiKey: ${OCTOPUS_API_KEY}" "${OCTO_BASE}/api/tasks/${id}/cancel" || true
    done
    [ "$(date +%s)" -gt "$deadline" ] && { echo "Octopus tasks of the twin still unfinished after 15 minutes" >&2; return 1; }
    sleep 20
  done
}

remove_hooks() {
  local env="$1" suffix="" sub_name eg_sub app_host sub_id repos repo ids id rg topic
  [ "$env" = "prod" ] || suffix="-${env}"
  sub_name="${SLUG}-digitaltwin${suffix}"
  eg_sub="twin-observer${suffix}"
  app_host="ca-${SLUG}-twin${suffix}"

  echo "=== Octopus subscription '${sub_name}'"
  sub_id=$(octo "${OCTO_BASE}/api/${OCTO_SPACE}/subscriptions?take=200" | jq -r --arg n "$sub_name" '[.Items[] | select(.Name == $n)][0].Id // empty')
  if [ -n "$sub_id" ]; then
    curl -fsS -o /dev/null -X DELETE -H "X-Octopus-ApiKey: ${OCTOPUS_API_KEY}" "${OCTO_BASE}/api/${OCTO_SPACE}/subscriptions/${sub_id}"
    echo "  deleted ${sub_id}"
  else echo "  none"; fi

  echo "=== Event Grid subscription '${eg_sub}'"
  for rg in $RESOURCE_GROUPS; do
    topic="eg-twin-${rg}"
    if az eventgrid system-topic event-subscription show -g "$rg" --system-topic-name "$topic" -n "$eg_sub" --query name -o tsv >/dev/null 2>&1; then
      az eventgrid system-topic event-subscription delete -g "$rg" --system-topic-name "$topic" -n "$eg_sub" --yes --output none
      echo "  ${rg}: deleted"
    else echo "  ${rg}: none"; fi
  done

  echo "=== GitHub repository hooks on ${app_host}"
  repos=$(curl -fsSL -H "Authorization: Bearer ${GH_PAT}" -H "Accept: application/vnd.github+json" \
      "https://api.github.com/orgs/${GITHUB_ORG}/repos?per_page=100&type=all&page=1" | jq -r '.[] | select(.archived | not) | .name')
  repos="$repos $(curl -fsSL -H "Authorization: Bearer ${GH_PAT}" -H "Accept: application/vnd.github+json" \
      "https://api.github.com/orgs/${GITHUB_ORG}/repos?per_page=100&type=all&page=2" | jq -r '.[] | select(.archived | not) | .name')"
  echo "  repositories read: $(echo $repos | wc -w), of ${SLUG}: $(echo $repos | tr ' ' '\n' | grep -c "^${SLUG}-" || true)"
  for repo in $repos; do
    case "$repo" in "${SLUG}"-*) ;; *) continue ;; esac
    code=$(curl -sS -o /tmp/hooks.json -w '%{http_code}' -H "Authorization: Bearer ${GH_PAT}" -H "Accept: application/vnd.github+json" \
        "https://api.github.com/repos/${GITHUB_ORG}/${repo}/hooks?per_page=100" || echo 000)
    if [ "$code" != "200" ]; then echo "  ${repo}: cannot list hooks (HTTP ${code}: $(jq -r '.message // empty' /tmp/hooks.json 2>/dev/null))"; continue; fi
    echo "  ${repo}: hooks read: $(jq 'length' /tmp/hooks.json 2>/dev/null || echo '?')"
    ids=$(jq -r --arg host "$app_host" '.[]? | select((.config.url // "") | test("^https://" + $host + "\\.[^/]+/hooks/github$")) | .id' /tmp/hooks.json)
    for id in $ids; do
      code=$(curl -sS -o /dev/null -w '%{http_code}' -X DELETE -H "Authorization: Bearer ${GH_PAT}" -H "Accept: application/vnd.github+json" \
        "https://api.github.com/repos/${GITHUB_ORG}/${repo}/hooks/${id}" || echo 000)
      if [ "$code" = "204" ]; then echo "  ${repo}: deleted hook ${id}"; else echo "  ${repo}: hook ${id} not deleted (HTTP ${code})"; fi
    done
  done
}

remove_instance() {
  local env="$1" suffix="" app db server
  [ "$env" = "prod" ] || suffix="-${env}"
  app="ca-${SLUG}-twin${suffix}"
  db="sqldb-${SLUG}-twin${suffix}"
  case "$app" in *twin*) ;; *) echo "Refusing: ${app} is not a twin app" >&2; exit 1 ;; esac

  remove_hooks "$env"

  echo "=== Container app ${app}"
  if az containerapp show -n "$app" -g "$RG" --query name -o tsv >/dev/null 2>&1; then
    az containerapp delete -n "$app" -g "$RG" --yes --output none
    echo "  deleted"
  else echo "  none"; fi

  echo "=== Database ${db}"
  server=$(az sql server list -g "$RG" --query "[?contains(name,'twin')].name | [0]" -o tsv)
  if [ -n "$server" ] && az sql db show -g "$RG" -s "$server" -n "$db" --query name -o tsv >/dev/null 2>&1; then
    az sql db delete -g "$RG" -s "$server" -n "$db" --yes --output none
    echo "  deleted ${server}/${db}"
  else echo "  none"; fi
}

remove_shared() {
  local left rg id type name
  left=$(az containerapp list -g "$RG" --query "[?contains(name,'twin')].name" -o tsv)
  if [ -n "$left" ]; then echo "Twin instances still exist, so the shared resources stay: ${left}" >&2; exit 1; fi

  # Dependency order: apps and jobs, event sources, data, messaging, vault, environment, workspace.
  for t in Microsoft.App/jobs Microsoft.EventGrid/systemTopics Microsoft.Sql/servers Microsoft.ServiceBus/namespaces \
           Microsoft.Storage/storageAccounts Microsoft.KeyVault/vaults Microsoft.App/managedEnvironments Microsoft.OperationalInsights/workspaces; do
    for rg in $RESOURCE_GROUPS; do
      while IFS=$'\t' read -r id name; do
        [ -n "$id" ] || continue
        case "$name" in *twin*) ;; *) echo "Refusing to delete ${name}: not a twin resource" >&2; exit 1 ;; esac
        echo "=== ${t} ${name} (${rg})"
        az resource delete --ids "$id" --output none
        echo "  deleted"
      done < <(az resource list -g "$rg" --resource-type "$t" --query "[?contains(name,'twin')].[id,name]" -o tsv)
    done
  done

  echo "=== What is left with twin in its name"
  for rg in $RESOURCE_GROUPS; do
    az resource list -g "$rg" --query "[?contains(name,'twin')].[type,name]" -o tsv
  done
  echo "(end of list)"
  echo "=== Octopus subscriptions of the twin left"
  octo "${OCTO_BASE}/api/${OCTO_SPACE}/subscriptions?take=200" | jq -r '.Items[] | select(.Name | test("digitaltwin")) | .Name'
  echo "(end of list)"
}

case "$WHICH" in
  tdd|uat|staging|prod) stop_octopus_twin_tasks; remove_instance "$WHICH" ;;
  shared) remove_shared ;;
  *) echo "usage: decommission-twin.sh tdd|uat|staging|prod|shared" >&2; exit 1 ;;
esac
