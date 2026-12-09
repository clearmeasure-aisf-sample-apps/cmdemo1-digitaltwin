# Octopus runbook "Journal compaction" (ADR-068), Bash, for the run's environment (tdd, uat, staging or prod):
#   1. journal retention one day per call until no backlog is left, then reorganize (deploy/scripts/journal-retention.sh)
#   2. raw intake retention (deploy/scripts/raw-retention.sh)
# Both scripts are embedded at apply time by deploy/octopus/terraform/runbook.tf (base64, so Octopus substitutes nothing
# in them); the runbook needs no package. Every call honors the twin's maintenance lock. Any error fails the run.
# The twin's API key is read from its container app into a variable and never printed.
set -euo pipefail
command -v jq >/dev/null || { curl -fsSL -o /tmp/jq https://github.com/jqlang/jq/releases/download/jq-1.7.1/jq-linux-amd64 && chmod +x /tmp/jq && export PATH="/tmp:$PATH"; }
ENVIRONMENT=$(get_octopusvariable "Octopus.Environment.Name")
RG=$(get_octopusvariable "Twin.ResourceGroup")
APP=$(get_octopusvariable "Twin.AppName")
[ "$ENVIRONMENT" != "prod" ] && APP="${APP}-${ENVIRONMENT}"
az login --service-principal -u "$(get_octopusvariable "Azure.ClientId")" -p "$(get_octopusvariable "Azure.ClientSecret")" \
  --tenant "$(get_octopusvariable "Azure.TenantId")" --output none
az account set --subscription "$(get_octopusvariable "Azure.SubscriptionId")"
az extension add --name containerapp --upgrade --only-show-errors --output none
FQDN=$(az containerapp show -n "$APP" -g "$RG" --query properties.configuration.ingress.fqdn -o tsv)
TWIN_API_KEY=$(az containerapp secret show -n "$APP" -g "$RG" --secret-name twin-api-key --query value -o tsv)
[ -n "$FQDN" ] && [ -n "$TWIN_API_KEY" ] || { echo "No endpoint or API key for ${APP} in ${RG}" >&2; exit 1; }
export TWIN_URL="https://${FQDN}" TWIN_API_KEY
WORK=$(mktemp -d)
printf '%s' '__JOURNAL_RETENTION_SH__' | base64 -d > "$WORK/journal-retention.sh"
printf '%s' '__RAW_RETENTION_SH__' | base64 -d > "$WORK/raw-retention.sh"
echo "Journal compaction on ${APP} (${ENVIRONMENT})"
bash "$WORK/journal-retention.sh" "${JOURNAL_COMPACTION_CALLS:-30}" true || { echo "Journal retention failed on ${ENVIRONMENT}" >&2; exit 1; }
echo "Raw retention on ${APP} (${ENVIRONMENT})"
bash "$WORK/raw-retention.sh" || { echo "Raw retention failed on ${ENVIRONMENT}" >&2; exit 1; }
echo "Journal compaction on ${ENVIRONMENT} done"
