#!/usr/bin/env bash
# Raw intake retention on demand (ADR-065): starts a detached run and follows it on /api/admin/storage (the ingress closes
# requests after 240 s). Fails when the run errors or is skipped because another maintenance job holds the lock (after
# a few retries). Used by the "Twin maintenance" workflow and the weekly journal compaction runbook (ADR-068).
# usage: raw-retention.sh; needs TWIN_URL and TWIN_API_KEY (never printed).
set -euo pipefail
: "${TWIN_URL:?}" "${TWIN_API_KEY:?}"
K="X-Twin-Key: ${TWIN_API_KEY}"
RETRIES="${RAW_RETENTION_SKIP_RETRIES:-4}"
for attempt in $(seq 1 "$RETRIES"); do
  curl -fsS -m 120 -X POST -H "$K" "${TWIN_URL}/api/admin/retention/run?wait=false" >/dev/null
  for _ in $(seq 1 240); do
    STATUS=$(curl -fsS -m 240 --retry 3 --retry-all-errors --retry-delay 15 -H "$K" "${TWIN_URL}/api/admin/storage" | jq -c .retention)
    [ "$(echo "$STATUS" | jq -r .running)" = "false" ] && break
    sleep 15
  done
  echo "$STATUS" | jq -c '{lastError, report: (.lastReport | {startedAt, finishedAt, skipped, rawSizeMbBefore, rawSizeMbAfter, archiveKeptFrom, archiveDaysDeleted, days: [.days[]? | {day, archived, pruned, reason}]})}'
  echo "$STATUS" | jq -e '.lastError == null' >/dev/null || { echo "Raw retention failed: $(echo "$STATUS" | jq -r .lastError)" >&2; exit 1; }
  SKIPPED=$(echo "$STATUS" | jq -r '.lastReport.skipped // empty')
  [ -z "$SKIPPED" ] && exit 0
  echo "raw retention skipped ($SKIPPED); retrying in 60 s" >&2; sleep 60
done
echo "Raw retention was skipped $RETRIES times: $SKIPPED" >&2
exit 1
