#!/usr/bin/env bash
# Post-deploy verification shared by GitHub Actions and the Octopus process, in two parts:
#
#   Release gate (blocks): what judges THIS release. The twin is healthy, serves the expected version, its intake
#   answers, and MCP answers. A failure here fails the deployment.
#
#   Capacity alarms (warn, never block): what judges the ENVIRONMENT, not the release: dead letters left over from
#   before, database usage against the Basic tier, and the projected rebuild peak. A release must be able to ship the
#   fix for a full database or a dead-letter backlog, so these print a warning (GitHub ::warning:: and the job summary)
#   instead of failing. Standard pipeline gate G11 (cmdemo1 pipeline standard). TWIN_STRICT_CAPACITY=true makes them
#   blocking again, for a one-off check.
#
# Calls retry: a revision that has just started is busy seeding and backfilling on a 5 DTU database.
set -euo pipefail
: "${TWIN_URL:?TWIN_URL is required}"
: "${TWIN_API_KEY:?TWIN_API_KEY is required}"
TWIN_URL="${TWIN_URL%/}"
K="X-Twin-Key: ${TWIN_API_KEY}"
get() { curl -fsS -m 90 --retry 5 --retry-all-errors --retry-delay 15 "$@"; }

ALARMS=0
alarm() {
  ALARMS=$((ALARMS + 1))
  echo "CAPACITY ALARM: $1"
  if [ -n "${GITHUB_ACTIONS:-}" ]; then echo "::warning title=Twin capacity alarm::$1"; fi
  if [ -n "${GITHUB_STEP_SUMMARY:-}" ]; then echo "- Capacity alarm (not a release gate): $1" >> "$GITHUB_STEP_SUMMARY"; fi
}

# ---- Release gate -------------------------------------------------------------------------------------------------
HEALTH=$(get "${TWIN_URL}/health")
echo "$HEALTH" | jq -c '{status, version}'
echo "$HEALTH" | jq -e '.status == "Healthy"' >/dev/null || { echo "Twin is not Healthy" >&2; exit 1; }
if [ -n "${EXPECTED_VERSION:-}" ]; then
  echo "$HEALTH" | jq -e --arg v "$EXPECTED_VERSION" '.version == $v' >/dev/null || { echo "Serving $(echo "$HEALTH" | jq -r .version), expected ${EXPECTED_VERSION}" >&2; exit 1; }
fi

INTAKE=$(get "${TWIN_URL}/api/intake/status")
echo "$INTAKE" | jq -c '{transport, depth, deadLetterCount}'
DEAD_LETTERS=$(echo "$INTAKE" | jq -r '.deadLetterCount // 0')
# Later checks (GitHub Actions) judge "no new dead letters" against this baseline.
if [ -n "${GITHUB_ENV:-}" ]; then echo "DEAD_LETTERS_BASELINE=${DEAD_LETTERS}" >> "$GITHUB_ENV"; fi

MCP=$(get -X POST "${TWIN_URL}/mcp" -H "$K" -H "Content-Type: application/json" -H "Accept: application/json, text/event-stream" \
  -d '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-03-26","capabilities":{},"clientInfo":{"name":"verify-twin","version":"1.0"}}}')
echo "$MCP" | grep -q '"serverInfo"' || { echo "MCP initialize did not answer" >&2; exit 1; }

# ---- Capacity alarms ----------------------------------------------------------------------------------------------
if [ "$DEAD_LETTERS" -gt 0 ]; then
  alarm "${DEAD_LETTERS} dead letter(s) present; replay with POST /api/admin/deadletters/replay or inspect /api/admin/deadletters"
fi

if STORAGE=$(get -H "$K" "${TWIN_URL}/api/admin/storage"); then
  echo "$STORAGE" | jq -c '{usedMb: .database.usedMb, maxMb: .database.maxMb, archiveEnabled: .archive.enabled, archiveDays: .archive.days}'
  echo "$STORAGE" | jq -e '.database.usedMb < 1500' >/dev/null \
    || alarm "Database at $(echo "$STORAGE" | jq -r .database.usedMb) MB, above 1500 MB of the Basic tier's 2 GB"
else
  alarm "Storage readout /api/admin/storage did not answer"
fi

# Rebuild budget: a rebuild must fit beside the live tables. TWIN_ALLOW_OVER_BUDGET=true silences this alarm.
if READOUT=$(get "${TWIN_URL}/api/storage"); then
  echo "$READOUT" | jq -c '{usedMb: .database.usedMb, journalMb: .journal.sizeMb, rawMb: .rawIntake.sizeMb, rebuild: .rebuild}'
  if [ "${TWIN_ALLOW_OVER_BUDGET:-false}" != "true" ]; then
    echo "$READOUT" | jq -e '.rebuild.withinBudget == true' >/dev/null \
      || alarm "Projected rebuild peak is over budget; archive the journal before a rebuild"
  fi
else
  alarm "Storage readout /api/storage did not answer"
fi

if [ "$ALARMS" -gt 0 ] && [ "${TWIN_STRICT_CAPACITY:-false}" = "true" ]; then
  echo "${ALARMS} capacity alarm(s) and TWIN_STRICT_CAPACITY=true" >&2
  exit 1
fi
echo "Twin verified at ${TWIN_URL} (release gate passed; ${ALARMS} capacity alarm(s))"
