#!/usr/bin/env bash
# Pushes one release candidate package to the space's built-in feed, creates the release, then follows it through
# tdd -> uat -> prod on the cmdemo1 lifecycle (#77). tdd is an automatic phase; uat and prod are manual phases, so once
# the previous environment's deployment has succeeded this script deploys the release to the next one (the way the
# other cmdemo1 projects are promoted from GitHub). Fails, and promotes no further, as soon as one deployment does not
# succeed. PROMOTE=false only follows deployments the lifecycle or a person starts.
set -euo pipefail
# Credential: OCTOPUS_ACCESS_TOKEN (OctopusDeploy/login, GitHub OIDC; CI) or OCTOPUS_API_KEY (an operator). Never echoed.
: "${OCTOPUS_URL:?}" "${VERSION:?}" "${PACKAGE_FILE:?}"
SPACE="${SPACE:-Spaces-355}"
PROJECT="${PROJECT:-cmdemo1-digitaltwin}"
ENVIRONMENTS="${ENVIRONMENTS:-tdd uat prod}"
PROMOTE="${PROMOTE:-true}"
B="${OCTOPUS_URL%/}"
if [ -n "${OCTOPUS_ACCESS_TOKEN:-}" ]; then H="Authorization: Bearer ${OCTOPUS_ACCESS_TOKEN}"
elif [ -n "${OCTOPUS_API_KEY:-}" ]; then H="X-Octopus-ApiKey: ${OCTOPUS_API_KEY}"
else echo "No Octopus credential: OCTOPUS_ACCESS_TOKEN (OctopusDeploy/login) or OCTOPUS_API_KEY" >&2; exit 1; fi
# Release notes name the commit ("Build <run> of <sha>, committed <time>"), as the other cmdemo1 apps' do: the system's
# auto-promote reads the commit from them (pipeline standard step 10).
RELEASE_NOTES="${RELEASE_NOTES:-}"
# Octopus Cloud answers 503 now and then; every call retries with backoff and shows the response body if it still fails.
api() {
  local out
  if ! out=$(curl -sS --fail-with-body --retry 6 --retry-all-errors --retry-delay 20 -H "$H" "$@"); then
    echo "Octopus call failed: ${*: -1}" >&2
    echo "$out" | head -c 1000 >&2
    return 1
  fi
  printf '%s' "$out"
}

echo "== Package $(basename "$PACKAGE_FILE")"
api -X POST -F "file=@${PACKAGE_FILE}" "${B}/api/${SPACE}/packages/raw?overwriteMode=IgnoreIfExists" | jq -c '{PackageId, Version}'

PROJECT_ID=$(api "${B}/api/${SPACE}/projects/${PROJECT}" | jq -r .Id)
RELEASE_ID=$(curl -sS -H "$H" "${B}/api/${SPACE}/projects/${PROJECT_ID}/releases/${VERSION}" | jq -r '.Id // empty')
if [ -z "$RELEASE_ID" ]; then
  RELEASE_ID=$(jq -n --arg space "$SPACE" --arg project "$PROJECT" --arg v "$VERSION" --arg notes "$RELEASE_NOTES" \
      '{spaceIdOrName: $space, projectName: $project, releaseVersion: $v, packageVersion: $v} + (if $notes == "" then {} else {releaseNotes: $notes} end)' \
    | api -X POST -H "Content-Type: application/json" -d @- "${B}/api/${SPACE}/releases/create/v1" | jq -r .ReleaseId)
fi
echo "Release ${VERSION}: ${RELEASE_ID} (${B}/app#/${SPACE}/projects/${PROJECT}/deployments/releases/${VERSION})"

ENVS_JSON=$(api "${B}/api/${SPACE}/environments/all")
SUMMARY="| Environment | Deployment | Started (UTC) | Finished (UTC) | Duration | State |\n| --- | --- | --- | --- | --- | --- |\n"
for ENV in $ENVIRONMENTS; do
  ENV_ID=$(echo "$ENVS_JSON" | jq -r --arg n "$ENV" '.[] | select(.Name == $n) | .Id')
  echo "== Waiting for ${ENV} (${ENV_ID})"
  TASK_ID=""
  FIRST="true"; [ "$ENV" = "${ENVIRONMENTS%% *}" ] || FIRST="false"
  if [ "$PROMOTE" = "true" ] && [ "$FIRST" = "false" ]; then
    TASK_ID=$(api "${B}/api/${SPACE}/releases/${RELEASE_ID}/deployments?take=20" | jq -r --arg e "$ENV_ID" '[.Items[] | select(.EnvironmentId == $e)][0].TaskId // empty')
    if [ -z "$TASK_ID" ]; then
      TASK_ID=$(jq -n --arg r "$RELEASE_ID" --arg e "$ENV_ID" '{ReleaseId: $r, EnvironmentId: $e, Comments: "Promoted by ci-deploy after the previous environment succeeded"}' \
        | api -X POST -H "Content-Type: application/json" -d @- "${B}/api/${SPACE}/deployments" | jq -r ".TaskId // empty")
      if [ -z "$TASK_ID" ]; then echo "Octopus did not start a ${ENV} deployment of ${VERSION}" >&2; exit 1; fi
      echo "Promoted ${VERSION} to ${ENV}: ${TASK_ID}"
    fi
  fi
  for i in $(seq 1 60); do
    [ -n "$TASK_ID" ] && break
    TASK_ID=$(api "${B}/api/${SPACE}/releases/${RELEASE_ID}/deployments?take=20" | jq -r --arg e "$ENV_ID" '[.Items[] | select(.EnvironmentId == $e)][0].TaskId // empty')
    [ -n "$TASK_ID" ] && break
    sleep 10
  done
  if [ -z "$TASK_ID" ]; then echo "No ${ENV} deployment was started for ${VERSION} within 10 minutes" >&2; exit 1; fi
  # Up to 2 hours per environment (15 s polls): tdd verify now runs a forced rebuild plus two replay rebuilds (~65 min, ADR-055).
  for i in $(seq 1 ${DEPLOY_WAIT_POLLS:-480}); do
    TASK=$(api "${B}/api/tasks/${TASK_ID}")
    STATE=$(echo "$TASK" | jq -r .State)
    case "$STATE" in Success|Failed|TimedOut|Canceled) break ;; esac
    sleep 15
  done
  echo "$TASK" | jq -c '{env: "'"$ENV"'", TaskId: .Id, State, StartTime, CompletedTime, Duration}'
  SUMMARY+="| ${ENV} | ${TASK_ID} | $(echo "$TASK" | jq -r .StartTime) | $(echo "$TASK" | jq -r .CompletedTime) | $(echo "$TASK" | jq -r .Duration) | ${STATE} |\n"
  if [ "$STATE" != "Success" ]; then
    echo "${ENV} deployment of ${VERSION} ended ${STATE}; last log lines:" >&2
    api "${B}/api/tasks/${TASK_ID}/raw" | tail -n 60 >&2 || true
    exit 1
  fi
done

if [ -n "${GITHUB_STEP_SUMMARY:-}" ]; then
  { echo "## Octopus release ${VERSION}"; echo; printf "%b" "$SUMMARY"; } >> "$GITHUB_STEP_SUMMARY"
fi
echo "Release ${VERSION} deployed to: ${ENVIRONMENTS}"
