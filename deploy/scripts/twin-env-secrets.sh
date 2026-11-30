#!/usr/bin/env bash
# Sourced (not run) by deploy-twin.sh and the Octopus verify step. For tdd and uat (#77) it points TWIN_API_KEY and
# WEBHOOK_SECRET at that environment's own values in the twin Key Vault (twin-api-key-<env>, webhook-secret-<env>),
# generating each once on first use like sql-admin-password. prod keeps the values it was given.
# Values are never echoed. Expects an Azure CLI session.
TWIN_ENVIRONMENT="${TWIN_ENVIRONMENT:-prod}"
if [ "$TWIN_ENVIRONMENT" != "prod" ]; then
  _twin_rg="${TWIN_RESOURCE_GROUP:-rg-${TWIN_SYSTEM_SLUG:-cmdemo1}-nonprod}"
  _twin_kv=$(az keyvault list -g "$_twin_rg" --query "[?tags.purpose=='digital-twin'].name | [0]" -o tsv)
  if [ -z "$_twin_kv" ]; then echo "No twin Key Vault in ${_twin_rg}; deploy prod first." >&2; return 1; fi
  # Sets the named variable; the value never passes through stdout (a mask line there would end up in the value).
  _twin_secret() {
    local var="$1" name="$2-${TWIN_ENVIRONMENT}" value
    value=$(az keyvault secret show --vault-name "$_twin_kv" --name "$name" --query value -o tsv 2>/dev/null || true)
    if [ -z "$value" ]; then
      value=$(python3 -c 'import secrets; print(secrets.token_urlsafe(32))')
      local file; file=$(mktemp); chmod 600 "$file"; printf '%s' "$value" > "$file"
      az keyvault secret set --vault-name "$_twin_kv" --name "$name" --file "$file" --output none
      rm -f "$file"
      echo "Generated Key Vault secret ${name} in ${_twin_kv}" >&2
    fi
    if [ -n "${GITHUB_ACTIONS:-}" ]; then echo "::add-mask::${value}"; fi
    printf -v "$var" '%s' "$value"
    export "${var?}"
  }
  _twin_secret TWIN_API_KEY twin-api-key
  _twin_secret WEBHOOK_SECRET webhook-secret
  unset -f _twin_secret
  unset _twin_rg _twin_kv
fi
