#!/usr/bin/env bash
# Journal retention one day per call (ADR-067): each call archives and compacts at most one backlog day (plus the late
# days the scheduled cap allows), honoring the maintenance lock; a skipped call (another job holds the lock) waits and
# tries again. After the last call, optionally reorganizes the journal's indexes so compacted pages are given back.
# usage: journal-retention.sh [calls=1] [reorganize=true]; needs TWIN_URL and TWIN_API_KEY (never printed).
set -euo pipefail
CALLS="${1:-1}"; REORGANIZE="${2:-true}"
: "${TWIN_URL:?}" "${TWIN_API_KEY:?}"
K="X-Twin-Key: ${TWIN_API_KEY}"
WAIT_SECONDS="${JOURNAL_RETENTION_WAIT_SECONDS:-5400}"

run() { # $1: reorganize flag for this call
  curl -fsS -m 120 -X POST -H "$K" "${TWIN_URL}/api/admin/journal-retention/run?maxDays=1&reorganize=$1&wait=false" >/dev/null
  local waited=0 status
  while :; do
    status=$(curl -fsS -m 120 --retry 3 --retry-all-errors --retry-delay 15 -H "$K" "${TWIN_URL}/api/admin/journal-retention/status")
    [ "$(echo "$status" | jq -r .running)" = "false" ] && break
    [ "$waited" -ge "$WAIT_SECONDS" ] && { echo "journal retention still running after ${WAIT_SECONDS}s" >&2; return 1; }
    sleep 15; waited=$((waited + 15))
  done
  echo "$status" | jq -c '{lastError, r: (.lastReport | {startedAt, finishedAt, skipped, backlog, archivedThroughBefore, archivedThroughAfter, target, journalMbBefore, journalMbAfter, reorganize, days: [.days[]? | {day, archived, supersededStateRemoved, lifecycleRemoved, reason}]})}'
  echo "$status" | jq -e '.lastError == null' >/dev/null || { echo "Journal retention failed" >&2; return 1; }
  LAST="$status"
}

for i in $(seq 1 "$CALLS"); do
  flag=false; [ "$i" -eq "$CALLS" ] && flag="$REORGANIZE"
  for attempt in 1 2 3 4; do
    run "$flag"
    [ "$(echo "$LAST" | jq -r '.lastReport.skipped // empty')" = "" ] && break
    echo "call $i skipped ($(echo "$LAST" | jq -r .lastReport.skipped)); retrying in 60 s"; sleep 60
  done
  if [ "$(echo "$LAST" | jq -r .lastReport.backlog)" = "false" ] && [ "$i" -lt "$CALLS" ]; then
    echo "no backlog left after call $i"
    if [ "$REORGANIZE" = "true" ]; then run true; fi
    break
  fi
done
