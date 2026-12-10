#!/usr/bin/env bash
# Deploys one twin release candidate: cancels a running rebuild (ADR-064, never blocked by one), deploys infra/main.bicep with the image,
# then waits until the new revision is ready and serving VERSION.
# TWIN_WHAT_IF=true is the gate used before the rollout: the image must be in the registry and a Bicep what-if of the
# release must delete nothing; nothing is deployed.
# Used by GitHub Actions (ci-deploy.yml) and by the Octopus process in deploy/octopus/terraform.
# TWIN_ENVIRONMENT (tdd | uat | staging | prod, default prod) picks the twin instance (#77): tdd, uat and staging get <app>-<env>, their own
# Basic database and intake queue, and their own API key and webhook secret from Key Vault (twin-env-secrets.sh).
# Expects an Azure CLI session (deploy/scripts/azure-login.sh). Secrets come from the environment only and are never echoed.
set -euo pipefail

: "${IMAGE:?IMAGE is required (registry/repository:tag)}"
: "${VERSION:?VERSION is required (the release candidate version the new revision must serve)}"
: "${ARM_CLIENT_ID:?}" "${ARM_CLIENT_SECRET:?}" "${ARM_TENANT_ID:?}" "${ARM_SUBSCRIPTION_ID:?}"
: "${OCTOPUS_URL:?}" "${OCTOPUS_API_KEY:?}" "${GH_PAT:?}"

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
SLUG="${TWIN_SYSTEM_SLUG:-cmdemo1}"
RG="${TWIN_RESOURCE_GROUP:-rg-${SLUG}-nonprod}"
TWIN_ENVIRONMENT="${TWIN_ENVIRONMENT:-prod}"
# Keep az warnings (e.g. the containerapp extension's "behavior altered" notice) off stderr; errors still show (#1384).
export AZURE_CORE_ONLY_SHOW_ERRORS=true
case "$TWIN_ENVIRONMENT" in tdd|uat|staging|prod) ;; *) echo "TWIN_ENVIRONMENT must be tdd, uat, staging or prod (was ${TWIN_ENVIRONMENT})" >&2; exit 1 ;; esac
ENV_SUFFIX=""; [ "$TWIN_ENVIRONMENT" = "prod" ] || ENV_SUFFIX="-${TWIN_ENVIRONMENT}"
APP="${TWIN_APP_NAME:-ca-${SLUG}-twin}${ENV_SUFFIX}"
ACR_NAME="${ACR_NAME:-acrcmdemo1chu4gq}"
# The registry is cmdemo1's, in cmdemo1's group (ADR-056: the twin stays in the existing groups).
ACR_RG="${ACR_RESOURCE_GROUP:-rg-${SLUG}-nonprod}"
DEPLOYMENT_NAME="${TWIN_DEPLOYMENT_NAME:-deploy-${SLUG}-twin}${ENV_SUFFIX}"
export TWIN_ENVIRONMENT TWIN_RESOURCE_GROUP="$RG" TWIN_SYSTEM_SLUG="$SLUG"
# shellcheck source=twin-env-secrets.sh
source "$ROOT/deploy/scripts/twin-env-secrets.sh"
: "${WEBHOOK_SECRET:?}" "${TWIN_API_KEY:?}"
echo "== Twin environment ${TWIN_ENVIRONMENT}: ${APP} in ${RG}"
# Another platform: TWIN_SYSTEM_SLUG names the twin's resources, TWIN_PLATFORM_FILE is its *.platform.json (docs/setup/README.md).
PLATFORM_JSON=""
if [ -n "${TWIN_PLATFORM_FILE:-}" ]; then PLATFORM_JSON=$(grep -vE '^[[:space:]]*//' "$TWIN_PLATFORM_FILE" | jq -c .); fi
# The Octopus package ships the compiled ARM template, so workers need no Bicep CLI; a checkout uses the Bicep source.
if [ -z "${TEMPLATE_FILE:-}" ]; then
  if [ -f "$ROOT/infra/main.json" ]; then TEMPLATE_FILE="$ROOT/infra/main.json"; else TEMPLATE_FILE="$ROOT/infra/main.bicep"; fi
fi
mask() { if [ -n "${GITHUB_ACTIONS:-}" ]; then echo "::add-mask::$1"; fi; }

WHAT_IF="${TWIN_WHAT_IF:-false}"
if [ "$WHAT_IF" = "true" ]; then
  echo "== Gate: ${IMAGE} is in ${ACR_NAME}"
  az acr repository show --name "$ACR_NAME" --image "${IMAGE#*/}" --query "{tag: name, createdTime: createdTime}" -o tsv
fi

if [ "$WHAT_IF" != "true" ]; then
echo "== A deploy or revert is never blocked by a rebuild (ADR-064)"
# Rebuilds run only as an operator job (deploy/scripts/twin-rebuild.sh), never in a deploy step. If one is running, it is
# cancelled: its shadow tables are discarded and live state is untouched (the swap is one transaction, so a cancel or a
# restart mid-swap rolls back). The deploy waits at most REBUILD_CANCEL_WAIT_SECONDS for it to stop, then proceeds anyway.
FQDN=$(az containerapp show -n "$APP" -g "$RG" --query properties.configuration.ingress.fqdn -o tsv 2>/dev/null || true)
if [ -n "$FQDN" ]; then
  status() {
    # A twin scaled to zero takes over a minute to start (#1384), so allow 150 s. A failed read is "unknown"; curl's
    # reason goes to the step log (fd 3), not stderr, so it does not mark the step with a warning.
    local err; err=$(mktemp)
    curl -fsS -m 150 -H "X-Twin-Key: ${TWIN_API_KEY}" "https://${FQDN}/api/admin/rebuild/status" 2>"$err" | jq -r '.running' 2>/dev/null || echo unknown
    [ -s "$err" ] && echo "Rebuild status probe failed: $(head -c 300 "$err")" >&3
    rm -f "$err"
  }
  exec 3>&1
  RUNNING=$(status)
  if [ "$RUNNING" = "true" ]; then
    curl -fsS -m 150 -H "X-Twin-Key: ${TWIN_API_KEY}" "https://${FQDN}/api/admin/rebuild/status" 2>/dev/null \
      | jq -c '{running, phase, rawEventsReplayedSoFar, startedAt}' || true
    echo "A rebuild is running; cancelling it so this deploy proceeds (live state is untouched)."
    curl -fsS -m 150 -X POST -H "X-Twin-Key: ${TWIN_API_KEY}" "https://${FQDN}/api/admin/rebuild/cancel" 2>/dev/null | jq -c . || echo "Cancel request failed; deploying anyway."
    WAIT="${REBUILD_CANCEL_WAIT_SECONDS:-300}"
    for _ in $(seq 1 $(( WAIT / 15 ))); do
      RUNNING=$(status)
      [ "$RUNNING" != "true" ] && break
      sleep 15
    done
    echo "Rebuild running after cancel: ${RUNNING}; deploying."
  else
    echo "No rebuild running (${RUNNING}); deploying."
  fi
else
  echo "Twin not deployed yet."
fi
fi

echo "== Deploying ${TEMPLATE_FILE##*/} to ${RG} with ${IMAGE}"
if [ "$WHAT_IF" != "true" ]; then az acr update --name "$ACR_NAME" --resource-group "$ACR_RG" --admin-enabled true --output none; fi
ACR_USER=$(az acr credential show --name "$ACR_NAME" --resource-group "$ACR_RG" --query username -o tsv)
ACR_PASS=$(az acr credential show --name "$ACR_NAME" --resource-group "$ACR_RG" --query 'passwords[0].value' -o tsv)
mask "$ACR_PASS"
DEPLOYER_OID=$(az ad sp show --id "$ARM_CLIENT_ID" --query id -o tsv)
KV_EXISTING=$(az keyvault list -g "$RG" --query "[?tags.purpose=='digital-twin'].name | [0]" -o tsv 2>/dev/null || echo "")
SQL_PASS=""
if [ -n "$KV_EXISTING" ]; then
  SQL_PASS=$(az keyvault secret show --vault-name "$KV_EXISTING" --name sql-admin-password --query value -o tsv 2>/dev/null || echo "")
fi
if [ -z "$SQL_PASS" ]; then
  SQL_PASS=$(python3 -c 'import secrets,string; chars=string.ascii_letters+string.digits+"-_.~"; print("Tw1!"+"".join(secrets.choice(chars) for _ in range(28)))')
fi
mask "$SQL_PASS"

PARAMS_FILE=$(mktemp)
chmod 600 "$PARAMS_FILE"
trap 'rm -f "$PARAMS_FILE"' EXIT
jq -n \
  --arg img "$IMAGE" --arg acrUser "$ACR_USER" --arg acrPass "$ACR_PASS" --arg oid "$DEPLOYER_OID" --arg sqlPass "$SQL_PASS" \
  --arg azCid "$ARM_CLIENT_ID" --arg azSec "$ARM_CLIENT_SECRET" --arg azTid "$ARM_TENANT_ID" --arg azSub "$ARM_SUBSCRIPTION_ID" \
  --arg octoUrl "$OCTOPUS_URL" --arg octoKey "$OCTOPUS_API_KEY" --arg ghPat "$GH_PAT" --arg whSec "$WEBHOOK_SECRET" --arg apiKey "$TWIN_API_KEY" --arg slug "$SLUG" --arg platformJson "$PLATFORM_JSON" --arg envName "$TWIN_ENVIRONMENT" \
  '{
    "$schema": "https://schema.management.azure.com/schemas/2019-04-01/deploymentParameters.json#",
    "contentVersion": "1.0.0.0",
    "parameters": {
      "containerImage": { "value": $img },
      "acrUsername": { "value": $acrUser },
      "acrPassword": { "value": $acrPass },
      "deployerObjectId": { "value": $oid },
      "sqlAdminPassword": { "value": $sqlPass },
      "azureClientId": { "value": $azCid },
      "azureClientSecret": { "value": $azSec },
      "azureTenantId": { "value": $azTid },
      "azureSubscriptionId": { "value": $azSub },
      "octopusUrl": { "value": $octoUrl },
      "octopusApiKey": { "value": $octoKey },
      "gitHubPat": { "value": $ghPat },
      "webhookSecret": { "value": $whSec },
      "twinApiKey": { "value": $apiKey },
      "systemSlug": { "value": $slug },
      "platformJson": { "value": $platformJson },
      "environmentName": { "value": $envName }
    }
  }' > "$PARAMS_FILE"
# Keep the globally named resources (Key Vault, SQL server, storage) on their existing suffix, so an in-place move of the
# twin's resources to another group (#74) does not make the next deploy create new ones. No vault yet: Bicep derives it.
COMPACT_SLUG=$(echo "$SLUG" | tr -d '-' | tr '[:upper:]' '[:lower:]')
NAME_SUFFIX="${TWIN_NAME_SUFFIX:-}"
if [ -n "$NAME_SUFFIX" ] && ! [[ "$NAME_SUFFIX" =~ ^[a-z0-9]{5}$ ]]; then
  echo "TWIN_NAME_SUFFIX must be 5 lowercase letters or digits (the existing resources' suffix); a wrong one would create new resources" >&2
  exit 1
fi
if [ -z "$NAME_SUFFIX" ] && [ -n "$KV_EXISTING" ]; then
  candidate="${KV_EXISTING#kv${COMPACT_SLUG}twin}"
  if [ "$candidate" != "$KV_EXISTING" ] && [[ "$candidate" =~ ^[a-z0-9]{5}$ ]]; then NAME_SUFFIX="$candidate"; fi
fi
if [ -n "$NAME_SUFFIX" ]; then
  jq --arg s "$NAME_SUFFIX" '.parameters.nameSuffix = { value: $s }' "$PARAMS_FILE" > "${PARAMS_FILE}.tmp" && mv "${PARAMS_FILE}.tmp" "$PARAMS_FILE"
  chmod 600 "$PARAMS_FILE"
fi
# The twin databases stay on Basic (decided Nov 22, 2026): the template only ever sets Basic 2 GB, and this script never
# passes or keeps another tier. tdd, uat and staging are always deployed Basic. If prod's database is off Basic (S0 since Nov 29),
# the deploy leaves it untouched and says so: shrinking prod's tier is a decision for a person, not a release.
DB_SUFFIX=""; [ "$TWIN_ENVIRONMENT" != "prod" ] && [ -n "$TWIN_ENVIRONMENT" ] && DB_SUFFIX="-${TWIN_ENVIRONMENT}"
if [ -z "$DB_SUFFIX" ]; then
  # Fail closed: a lookup error must not fall through to a tier change on prod (the server name carries a 5-char suffix).
  SQL_SERVER_EXISTING=$(az sql server list -g "$RG" --query "[?starts_with(name, 'sql-${SLUG}-twin-')].name | [0]" -o tsv)
  if [ -n "$SQL_SERVER_EXISTING" ]; then
    if CUR_SKU=$(az sql db show -g "$RG" -s "$SQL_SERVER_EXISTING" -n "sqldb-${SLUG}-twin" --query currentServiceObjectiveName -o tsv 2>&1); then
      :
    elif echo "$CUR_SKU" | grep -qiE "ResourceNotFound|was not found"; then
      CUR_SKU=""   # first deploy of this database
    else
      echo "Could not read the prod database tier; refusing to deploy a possible tier change" >&2
      exit 1
    fi
    if [ -n "$CUR_SKU" ] && [ "$CUR_SKU" != "Basic" ]; then
      echo "WARNING: prod database is on ${CUR_SKU}, not Basic (policy: Basic). Leaving its tier untouched; scaling it back needs a decision."
      jq '.parameters.manageSqlDatabaseTier = { value: false }' "$PARAMS_FILE" > "${PARAMS_FILE}.tmp" && mv "${PARAMS_FILE}.tmp" "$PARAMS_FILE"
      chmod 600 "$PARAMS_FILE"
    fi
  fi
fi
# TWIN_INTAKE_TRANSPORT=SqlServer is the fallback switch off Service Bus (the namespace stays); empty keeps the Bicep default.
# Cost (Jeffrey, Dec 9 2026): tdd, uat and staging prove releases only and scale to zero (no polling or webhooks) unless
# TWIN_MIRROR_ENVIRONMENT=true asks for live mirroring (ADR-055). prod always mirrors.
TWIN_MIRROR_ENVIRONMENT="${TWIN_MIRROR_ENVIRONMENT:-false}"
if [ "$TWIN_MIRROR_ENVIRONMENT" = "true" ]; then
  jq '.parameters.mirrorEnvironment = { value: true }' "$PARAMS_FILE" > "${PARAMS_FILE}.tmp" && mv "${PARAMS_FILE}.tmp" "$PARAMS_FILE"
  chmod 600 "$PARAMS_FILE"
else
  jq '.parameters.mirrorEnvironment = { value: false }' "$PARAMS_FILE" > "${PARAMS_FILE}.tmp" && mv "${PARAMS_FILE}.tmp" "$PARAMS_FILE"
  chmod 600 "$PARAMS_FILE"
fi
if [ -n "${TWIN_INTAKE_TRANSPORT:-}" ]; then
  jq --arg t "$TWIN_INTAKE_TRANSPORT" '.parameters.intakeTransport = { value: $t }' "$PARAMS_FILE" > "${PARAMS_FILE}.tmp" && mv "${PARAMS_FILE}.tmp" "$PARAMS_FILE"
  chmod 600 "$PARAMS_FILE"
fi

if [ "$WHAT_IF" = "true" ]; then
  echo "== Gate: Bicep what-if for ${VERSION}"
  CHANGES=$(az deployment group what-if --resource-group "$RG" --name "$DEPLOYMENT_NAME" --template-file "$TEMPLATE_FILE" \
    --parameters "@${PARAMS_FILE}" --no-pretty-print --query "changes[].[changeType, resourceId]" -o tsv)
  echo "$CHANGES" | cut -f1 | sort | uniq -c
  echo "$CHANGES" | awk -F'\t' '$1 != "Ignore" && $1 != "NoChange" { print "  " $1 ": " $2 }' | sed -E 's#/subscriptions/[^/]+#/subscriptions/<sub>#'
  if echo "$CHANGES" | grep -q '^Delete'; then echo "What-if would delete resources; refusing to promote ${VERSION}" >&2; exit 1; fi
  # A first tdd, uat or staging release has no app yet; the what-if above shows it being created.
  FQDN=$(az containerapp show -n "$APP" -g "$RG" --query properties.configuration.ingress.fqdn -o tsv 2>/dev/null || true)
  if [ -n "${TWIN_OUTPUT_FILE:-}" ] && [ -n "$FQDN" ]; then echo "https://${FQDN}" > "$TWIN_OUTPUT_FILE"; fi
  echo "Gate passed for ${VERSION}"
  exit 0
fi

TWIN_URL=$(az deployment group create \
  --resource-group "$RG" \
  --name "$DEPLOYMENT_NAME" \
  --template-file "$TEMPLATE_FILE" \
  --parameters "@${PARAMS_FILE}" \
  --query properties.outputs.twinUrl.value \
  -o tsv)
echo "Deployed Digital Twin at ${TWIN_URL}"

echo "== Waiting for the new revision to be ready and serving ${VERSION}"
az extension add --name containerapp --upgrade --only-show-errors --output none
READY_OK=false
for i in $(seq 1 60); do
  # --only-show-errors: the containerapp extension's "behavior altered" warning goes to stderr and marks the step with a warning.
  LATEST=$(az containerapp show -g "$RG" -n "$APP" --query properties.latestRevisionName -o tsv --only-show-errors)
  READY=$(az containerapp show -g "$RG" -n "$APP" --query properties.latestReadyRevisionName -o tsv --only-show-errors)
  SERVED=$(curl -fsS -m 30 "${TWIN_URL}/health" 2>/dev/null | jq -r '.version // "unknown"' || echo unknown)
  echo "$(date -u +%T) latest=${LATEST} ready=${READY} served=${SERVED} expected=${VERSION}"
  if [ "$LATEST" = "$READY" ] && [ "$SERVED" = "$VERSION" ]; then READY_OK=true; break; fi
  sleep 10
done
if [ "$READY_OK" != "true" ]; then
  echo "Revision ${LATEST} did not become ready serving ${VERSION}" >&2
  az containerapp revision list -g "$RG" -n "$APP" --query "[?properties.active].{name:name, health:properties.healthState, running:properties.runningState, image:properties.template.containers[0].image}" -o table
  az containerapp logs show -g "$RG" -n "$APP" --revision "$LATEST" --type console --tail 80 --format text 2>&1 \
    | grep -viE "password|secret|pwd=|key=" | grep -E "fail:|crit:|Exception|Unhandled|Timeout" | head -40 || true
  exit 1
fi
echo "Revision ${LATEST} is ready and serving ${VERSION}"

# ADR-055: a mirroring non-prod twin (tdd, uat, staging) takes live webhooks of its own (GitHub repository hooks, an Octopus subscription and
# an Event Grid subscription on every resource group of the system), registered with its own webhook secret. The Octopus "Register hooks"
# step does this for prod; the non-prod twins do it here, so the Octopus process needs no change. Idempotent.
if [ "$TWIN_ENVIRONMENT" != "prod" ] && [ "$TWIN_MIRROR_ENVIRONMENT" = "true" ]; then
  echo "== Registering ${TWIN_ENVIRONMENT} twin hooks (mirrors all stages)"
  TWIN_URL="$TWIN_URL" TWIN_ENVIRONMENT="$TWIN_ENVIRONMENT" ENABLE_EVENT_GRID_DEPLOY="${ENABLE_EVENT_GRID_DEPLOY:-true}" \
    bash "$ROOT/scripts/register-hooks.sh"
elif [ "$TWIN_ENVIRONMENT" != "prod" ]; then
  # A release-proving twin takes no live calls, so it can scale to zero: remove hooks an earlier mirroring release made.
  echo "== Removing ${TWIN_ENVIRONMENT} twin hooks (release-proving only, scales to zero)"
  TWIN_URL="$TWIN_URL" TWIN_ENVIRONMENT="$TWIN_ENVIRONMENT" bash "$ROOT/scripts/unregister-hooks.sh" \
    || echo "WARNING: could not remove every ${TWIN_ENVIRONMENT} twin hook; a remaining hook only wakes the app"
fi

if [ -n "${GITHUB_OUTPUT:-}" ]; then echo "twin_url=${TWIN_URL}" >> "$GITHUB_OUTPUT"; fi
if [ -n "${TWIN_OUTPUT_FILE:-}" ]; then echo "$TWIN_URL" > "$TWIN_OUTPUT_FILE"; fi
