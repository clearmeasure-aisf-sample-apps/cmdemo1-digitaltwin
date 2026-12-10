#!/usr/bin/env bash
# Removes the live hooks of a non-mirroring tdd, uat or staging twin (cost decision of Jeffrey, Dec 9 2026): with
# mirrorEnvironment false the instance only proves releases and scales to zero, so nothing may keep calling it.
# Undoes what register-hooks.sh made for this instance only: its Octopus subscription (<slug>-digitaltwin-<env>), its Event
# Grid subscription (twin-observer-<env>) on each resource group's system topic, and the GitHub repository hooks whose URL
# is on this instance's host. Never touches prod's hooks. Idempotent; secrets come from the environment and are never echoed.
set -euo pipefail

: "${TWIN_URL:?TWIN_URL is required}" "${GH_PAT:?}" "${OCTOPUS_URL:?}" "${OCTOPUS_API_KEY:?}"
TWIN_ENVIRONMENT="${TWIN_ENVIRONMENT:?TWIN_ENVIRONMENT is required}"
if [ "$TWIN_ENVIRONMENT" = "prod" ]; then echo "unregister-hooks.sh never runs for prod" >&2; exit 1; fi

TWIN_URL="${TWIN_URL%/}"
SLUG="${TWIN_SYSTEM_SLUG:-cmdemo1}"
GITHUB_ORG="${TWIN_GITHUB_ORG:-clearmeasure-aisf-sample-apps}"
OCTO_BASE="${OCTOPUS_URL%/}"
OCTO_SPACE="${TWIN_OCTOPUS_SPACE:-Spaces-355}"
SUB_NAME="${TWIN_NAME:-${SLUG}-digitaltwin}-${TWIN_ENVIRONMENT}"
EG_SUBSCRIPTION="twin-observer-${TWIN_ENVIRONMENT}"
RESOURCE_GROUPS="${TWIN_RESOURCE_GROUPS:-rg-${SLUG}-nonprod rg-${SLUG}-prod}"
APP_HOST=$(echo "$TWIN_URL" | sed -E 's#^https?://([^.]+)\..*#\1#')
case "$APP_HOST" in *-"$TWIN_ENVIRONMENT") ;; *) echo "Host ${APP_HOST} is not a ${TWIN_ENVIRONMENT} twin; refusing" >&2; exit 1 ;; esac

echo "=== 1. Octopus subscription '${SUB_NAME}'"
SUB_ID=$(curl -fsSL -H "X-Octopus-ApiKey: ${OCTOPUS_API_KEY}" "${OCTO_BASE}/api/${OCTO_SPACE}/subscriptions?take=200" \
  | jq -r --arg n "$SUB_NAME" '[.Items[] | select(.Name == $n)][0].Id // empty')
if [ -n "$SUB_ID" ]; then
  curl -fsS -o /dev/null -X DELETE -H "X-Octopus-ApiKey: ${OCTOPUS_API_KEY}" "${OCTO_BASE}/api/${OCTO_SPACE}/subscriptions/${SUB_ID}"
  echo "  deleted ${SUB_ID}"
else
  echo "  none"
fi

echo "=== 2. Event Grid subscriptions '${EG_SUBSCRIPTION}'"
for rg in $RESOURCE_GROUPS; do
  TOPIC="eg-twin-${rg}"
  if az eventgrid system-topic event-subscription show -g "$rg" --system-topic-name "$TOPIC" -n "$EG_SUBSCRIPTION" --query name -o tsv >/dev/null 2>&1; then
    az eventgrid system-topic event-subscription delete -g "$rg" --system-topic-name "$TOPIC" -n "$EG_SUBSCRIPTION" --yes --output none
    echo "  ${rg}: deleted"
  else
    echo "  ${rg}: none"
  fi
done

echo "=== 3. GitHub repository hooks on ${APP_HOST}"
REPOS=$(curl -fsSL -H "Authorization: Bearer ${GH_PAT}" -H "Accept: application/vnd.github+json" \
    "https://api.github.com/orgs/${GITHUB_ORG}/repos?per_page=100&type=all" \
  | jq -r --arg p "${SLUG}-" '.[] | select((.name | startswith($p)) and (.archived | not)) | .name')
for repo in $REPOS; do
  IDS=$(curl -fsSL -H "Authorization: Bearer ${GH_PAT}" -H "Accept: application/vnd.github+json" \
      "https://api.github.com/repos/${GITHUB_ORG}/${repo}/hooks" 2>/dev/null \
    | jq -r --arg host "$APP_HOST" '.[]? | select((.config.url // "") | test("^https://" + $host + "\\.[^/]+/hooks/github$")) | .id' || true)
  for id in $IDS; do
    curl -fsS -o /dev/null -X DELETE -H "Authorization: Bearer ${GH_PAT}" -H "Accept: application/vnd.github+json" \
      "https://api.github.com/repos/${GITHUB_ORG}/${repo}/hooks/${id}" && echo "  ${repo}: deleted hook ${id}"
  done
done
echo "Hooks of the ${TWIN_ENVIRONMENT} twin removed"
