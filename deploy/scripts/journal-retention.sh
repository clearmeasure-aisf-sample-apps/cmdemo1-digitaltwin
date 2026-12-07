#!/usr/bin/env bash
# Journal retention one day per call (ADR-067): each call archives and compacts at most one backlog day (plus the late
# days the scheduled cap allows), honoring the maintenance lock; a skipped call (another job holds the lock) waits and
# tries again. Stops early when no backlog is left. After the last call, optionally reorganizes the journal's indexes so
# compacted pages are given back. Fails when a call errors, stays skipped, or the reorganize reports an error.
# usage: journal-retention.sh [calls=1] [reorganize=true]; needs TWIN_URL and TWIN_API_KEY (never printed).
set -euo pipefail
CALLS="${1:-1}"; REORGANIZE="${2:-true}"
: "${TWIN_URL:?}" "${TWIN_API_KEY:?}"
K="X-Twin-Key: ${TWIN_API_KEY}"
WAIT_SECONDS="${JOURNAL_RETENTION_WAIT_SECONDS:-5400}"
SKIP_RETRIES="${JOURNAL_RETENTION_SKIP_RETRIES:-4}"
LAST=""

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
  echo "$status" | jq -e '.lastError == null' >/dev/null || { echo "Journal retention failed: $(echo "$status" | jq -r .lastError)" >&2; return 1; }
  LAST="$status"
}

# One call, retried while another maintenance job holds the lock; fails when it stays skipped.
call() { # $1: reorganize flag
  for attempt in $(seq 1 "$SKIP_RETRIES"); do
    run "$1"
    local skipped; skipped=$(echo "$LAST" | jq -r '.lastReport.skipped // empty')
    [ -z "$skipped" ] && return 0
    echo "journal retention skipped ($skipped); retrying in 60 s" >&2; sleep 60
  done
  echo "Journal retention was skipped $SKIP_RETRIES times: $(echo "$LAST" | jq -r .lastReport.skipped)" >&2
  return 1
}

for i in $(seq 1 "$CALLS"); do
  flag=false; [ "$i" -eq "$CALLS" ] && flag="$REORGANIZE"
  call "$flag"
  if [ "$(echo "$LAST" | jq -r .lastReport.backlog)" = "false" ] && [ "$i" -lt "$CALLS" ]; then
    echo "no backlog left after call $i"
    if [ "$REORGANIZE" = "true" ]; then call true; fi
    break
  fi
done
if [ "$REORGANIZE" = "true" ]; then
  echo "$LAST" | jq -e '.lastReport.reorganize != null and .lastReport.reorganize.error == null' >/dev/null \
    || { echo "Reorganize failed or did not run: $(echo "$LAST" | jq -c .lastReport.reorganize)" >&2; exit 1; }
fi
