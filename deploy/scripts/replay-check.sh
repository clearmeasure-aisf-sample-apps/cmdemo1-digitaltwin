#!/usr/bin/env bash
# Replay checks run by every twin deploy (Verify twin, tdd, uat and prod): a release must pass them before it is promoted.
#   1. Durable intake: signed test webhooks are captured and processed into the event journal, with no dead letters.
#   2. Replay, bounded (ADR-057/058): the newest REPLAY_WINDOW raw events normalized twice must give identical facts.
# No rebuild runs here (ADR-064). Full or forced semantic rebuilds are an operator job: deploy/scripts/twin-rebuild.sh, run
# by the "Twin maintenance" workflow. Journal rows from before ADR-055 are reported with a pointer to that job.
# Needs TWIN_URL, TWIN_API_KEY and WEBHOOK_SECRET (that environment's own values). Secrets are never echoed.
set -euo pipefail
exec 3>&1  # the step log, for reports printed inside captured functions
: "${TWIN_URL:?}" "${TWIN_API_KEY:?}" "${WEBHOOK_SECRET:?}"
TWIN_URL="${TWIN_URL%/}"
LABEL="${REPLAY_LABEL:-$(date -u +%Y%m%d%H%M%S)}"
K="X-Twin-Key: ${TWIN_API_KEY}"
get() { curl -fsS -m 90 --retry 5 --retry-all-errors --retry-delay 15 "$@"; }

echo "== Replay check 1: signed webhooks through durable intake"
DELIVERIES=()
for n in 1 2 3; do
  DELIVERY="twin-replay-${LABEL}-${n}"
  BODY=$(jq -cn --arg d "$DELIVERY" '{zen:"Twin replay check", hook_id:0, repository:{name:"cmdemo1-digitaltwin", full_name:"clearmeasure-aisf-sample-apps/cmdemo1-digitaltwin"}, sender:{login:"twin-replay-check"}, delivery:$d}')
  SIG=$(printf '%s' "$BODY" | openssl dgst -sha256 -hmac "$WEBHOOK_SECRET" -r | cut -d' ' -f1)
  get -X POST "${TWIN_URL}/hooks/github" -H "Content-Type: application/json" -H "X-GitHub-Event: ping" \
    -H "X-GitHub-Delivery: ${DELIVERY}" -H "X-Hub-Signature-256: sha256=${SIG}" -d "$BODY" | jq -e '.captured == true' >/dev/null
  DELIVERIES+=("github:${DELIVERY}")
done
KEYS=$(printf '%s\n' "${DELIVERIES[@]}" | jq -R . | jq -sc .)
for i in $(seq 1 150); do
  FOUND=$(get -H "$K" "${TWIN_URL}/api/events?source=GitHub&limit=200" | jq --argjson keys "$KEYS" '[.[] | select(.idempotencyKey as $k | $keys | index($k))] | length')
  if [ "$FOUND" -eq "${#DELIVERIES[@]}" ]; then echo "All ${FOUND} test webhooks processed into the journal"; break; fi
  if [ "$i" -eq 150 ]; then echo "Only ${FOUND}/${#DELIVERIES[@]} test webhooks were processed within 5 minutes" >&2; exit 1; fi
  sleep 2
done
# A mirroring instance (ADR-055) keeps capturing live events, so wait for a moment where everything captured is processed.
settle() {
  for i in $(seq 1 60); do
    INTAKE=$(get -H "$K" "${TWIN_URL}/api/intake")
    if echo "$INTAKE" | jq -e '.depth == 0 and .capturedTotal == .processedTotal' >/dev/null; then break; fi
    sleep 5
  done
}
settle
echo "$INTAKE" | jq -c '{transport, depth, deadLetterCount, capturedTotal, processedTotal}'
echo "$INTAKE" | jq -e '.depth == 0 and .deadLetterCount == 0 and .capturedTotal == .processedTotal' >/dev/null \
  || { echo "Intake did not settle with zero dead letters" >&2; exit 1; }

if [ -n "${REPLAY_MODE:-}" ] && [ "${REPLAY_MODE}" != "bounded" ]; then
  echo "REPLAY_MODE=${REPLAY_MODE} is not run in a deploy (ADR-064): use deploy/scripts/twin-rebuild.sh (Twin maintenance workflow)" >&2
  exit 1
fi
# ADR-055 semantic change: journal rows that name no system cannot equal a rebuild. Rebuilding them is the operator's
# maintenance job, not this gate; the bounded check below does not depend on them. An unreadable count is reported as such.
LEGACY=$( (get -H "$K" "${TWIN_URL}/api/admin/rebuild/semantics" || echo '{}') | jq -r '.legacyJournalRows // "unknown"')
if [ "$LEGACY" != "0" ]; then
  echo "::warning::${LEGACY} journal rows predate ADR-055 (no system); run the semantic rebuild as maintenance: deploy/scripts/twin-rebuild.sh semantic (Twin maintenance workflow)"
fi
WINDOW="${REPLAY_WINDOW:-$([ "${TWIN_ENVIRONMENT:-}" = "tdd" ] && echo 2000 || echo 5000)}"
echo "== Replay check 2 (bounded, ADR-057/058): newest ${WINDOW} raw events normalized twice"
REPORT=$(curl -fsS -m 600 --retry 2 --retry-all-errors --retry-delay 15 -X POST -H "$K" "${TWIN_URL}/api/admin/replay-check?window=${WINDOW}")
echo "$REPORT" | jq -c '{rawEvents, facts, passA, passB, identical, journalComplete, missingFromJournal, stateFactsMissingFromJournal, failures, sampleMissing, sampleFailures}'
echo "$REPORT" | jq -e '.passed == true' >/dev/null \
  || { echo "Bounded replay check failed: the two passes differ or a raw event did not normalize" >&2; exit 1; }
# Reported, not yet failed (ADR-057): facts in the window that are not in the live journal.
echo "$REPORT" | jq -e '.journalComplete == true' >/dev/null \
  || echo "::warning::$(echo "$REPORT" | jq -r .missingFromJournal) facts in the window are not in the live journal (see sampleMissing)"
echo "Replay checks passed: $(echo "$REPORT" | jq -r .rawEvents) raw events normalized twice with identical facts ($(echo "$REPORT" | jq -r .passA))"
exit 0
