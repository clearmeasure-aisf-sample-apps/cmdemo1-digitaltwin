#!/usr/bin/env bash
# Replay checks for the twin's tdd and uat instances (#77): a release must pass them there before prod deploys it.
#   1. Durable intake: signed test webhooks are captured and processed into the event journal, with no dead letters.
#   2. Replay. tdd (every merge): the bounded check (ADR-057). uat or REPLAY_MODE=full: rebuild all twin state from raw events
#      twice; pass 1 must swap with identical read models and no failed raw events; pass 2 must be identical in every
#      fingerprint, journal included.
# tdd and uat have their own small database (each mirrors every stage, ADR-055), so the rebuild is quick and never touches prod.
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

# ADR-057: which replay check runs. tdd follows every merge to main, so it runs the bounded check (minutes): the newest
# REPLAY_WINDOW processed raw events normalized twice must give identical facts that are already in the journal. uat (and
# REPLAY_MODE=full anywhere) keeps the full double rebuild below, which takes about an hour on the Basic tier.
REPLAY_MODE="${REPLAY_MODE:-$([ "${TWIN_ENVIRONMENT:-}" = "uat" ] && echo full || echo bounded)}"
if [ "$REPLAY_MODE" = "bounded" ]; then
  echo "== Replay check 2 (bounded, ADR-057): newest ${REPLAY_WINDOW:-2000} raw events normalized twice"
  REPORT=$(curl -fsS -m 600 --retry 2 --retry-all-errors --retry-delay 15 -X POST -H "$K" "${TWIN_URL}/api/admin/replay-check?window=${REPLAY_WINDOW:-2000}")
  echo "$REPORT" | jq -c '{rawEvents, facts, passA, passB, identical, journalComplete, missingFromJournal, stateFactsMissingFromJournal, failures, sampleMissing, sampleFailures}'
  echo "$REPORT" | jq -e '.passed == true' >/dev/null \
    || { echo "Bounded replay check failed: the two passes differ or a raw event did not normalize" >&2; exit 1; }
  # Reported, not yet failed (ADR-057): facts in the window that are not in the live journal.
  echo "$REPORT" | jq -e '.journalComplete == true' >/dev/null \
    || echo "::warning::$(echo "$REPORT" | jq -r .missingFromJournal) facts in the window are not in the live journal (see sampleMissing)"
  echo "Replay checks passed: $(echo "$REPORT" | jq -r .rawEvents) raw events normalized twice with identical facts ($(echo "$REPORT" | jq -r .passA))"
  exit 0
fi

echo "== Replay check 2: rebuild from raw events twice"
rebuild() {
  local previous="$1" status=""
  get -X POST -H "$K" "${TWIN_URL}/api/admin/rebuild?wait=false${FORCE_QUERY:-}" >/dev/null
  # Since ADR-055 every instance holds every stage, so a full rebuild takes about 20-25 minutes on the Basic tier: wait by
  # the clock, not by a poll count (REPLAY_REBUILD_MINUTES, default 75: Basic tier, Dec 5 rebuilds took 36-50 minutes).
  local deadline=$(( $(date +%s) + ${REPLAY_REBUILD_MINUTES:-75} * 60 ))
  while :; do
    status=$(get -H "$K" "${TWIN_URL}/api/admin/rebuild/status")
    if echo "$status" | jq -e --arg p "$previous" '.running == false and ((.lastReport != null and .lastReport.startedAt != $p) or .lastError != null)' >/dev/null; then break; fi
    if [ "$(date +%s)" -ge "$deadline" ]; then echo "Rebuild did not finish within ${REPLAY_REBUILD_MINUTES:-75} minutes" >&2; exit 1; fi
    sleep 10
  done
  # The function's stdout is captured, so the report goes to the step log through fd 3, not stderr (stderr marks the step with a warning).
  echo "$status" | jq -c '{lastError, report: (.lastReport | {swapped, identical, readModelsIdentical, rawEventsReplayed, rawEventsFailed, journalEventsRebuilt, differences})}' >&3
  printf '%s' "$status"
}
captured() { get -H "$K" "${TWIN_URL}/api/intake" | jq -r .capturedTotal; }
# A pass that differs only because live events were captured while it ran (a mirroring instance never stops intake) is
# repeated once intake settles, up to REPLAY_ATTEMPTS times. A pass that differs with no live event in between, has failed
# raw events or ends in an error fails at once: that is a real replay defect.
ATTEMPTS="${REPLAY_ATTEMPTS:-3}"
pass() {
  local name="$1" previous="$2" check="$3" before after status
  for attempt in $(seq 1 "$ATTEMPTS"); do
    before=$(captured)
    status=$(rebuild "$previous")
    after=$(captured)
    if echo "$status" | jq -e "$check" >/dev/null; then printf '%s' "$status"; return 0; fi
    if ! echo "$status" | jq -e '.lastError == null and .lastReport.rawEventsFailed == 0' >/dev/null || [ "$before" = "$after" ] || [ "$attempt" -eq "$ATTEMPTS" ]; then
      echo "Rebuild ${name} failed (attempt ${attempt}; live events captured during it: $((after - before)))" >&2; return 1
    fi
    echo "Rebuild ${name} differed while $((after - before)) live events arrived; settling intake and repeating (attempt $((attempt + 1)) of ${ATTEMPTS})" >&3
    previous=$(echo "$status" | jq -r '.lastReport.startedAt // ""')
    settle
  done
}
# ADR-055: journal rows that name no system were written under the old semantics (ADR-052 dropped other stages' facts), so
# live state cannot equal a rebuild once. While any are left, pass 1 is a forced rebuild that must swap with no failed raw
# events; pass 2 must then be identical in every fingerprint, as always, so a real replay defect still fails the release.
# An unreadable count keeps the strict check (it can only make a release fail on the drift, never pass a defect).
LEGACY=$( (get -H "$K" "${TWIN_URL}/api/admin/rebuild/semantics" || echo '{}') | jq -r '.legacyJournalRows // 0')
if [ "$LEGACY" -gt 0 ]; then
  echo "${LEGACY} journal rows predate ADR-055 (no system): pass 1 is a forced semantic rebuild"
  FORCE_QUERY="&force=true"
  FIRST=$(pass "pass 1 (semantic)" "" '.lastError == null and .lastReport.swapped == true and .lastReport.rawEventsFailed == 0') \
    || { echo "Forced semantic rebuild (pass 1) did not swap cleanly" >&2; exit 1; }
  FORCE_QUERY=""
else
  FIRST=$(pass "pass 1" "" '.lastError == null and .lastReport.swapped == true and .lastReport.readModelsIdentical == true and .lastReport.rawEventsFailed == 0') \
    || { echo "Rebuild pass 1 did not reproduce identical read models" >&2; exit 1; }
fi
SECOND=$(pass "pass 2" "$(echo "$FIRST" | jq -r .lastReport.startedAt)" '.lastError == null and .lastReport.identical == true') \
  || { echo "Rebuild pass 2 was not identical" >&2; exit 1; }
echo "Replay checks passed: $(echo "$SECOND" | jq -r .lastReport.rawEventsReplayed) raw events replayed twice with identical results"
