#!/usr/bin/env bash
# Operator maintenance for one twin instance (ADR-064): rebuilds run here, never in a deploy step.
#   twin-rebuild.sh status            the rebuild's state and the count of journal rows from before ADR-055
#   twin-rebuild.sh semantic          one forced rebuild while journal rows from before ADR-055 remain (FORCE=true: always);
#                                     it must swap with no failed raw events
#   twin-rebuild.sh full              rebuild from raw events twice: pass 1 swaps with identical read models, pass 2 is
#                                     identical in every fingerprint (the former REPLAY_MODE=full of replay-check.sh)
#   twin-rebuild.sh cancel            stop a running rebuild (its shadow is discarded; live state is untouched)
# A deploy or revert of the same instance cancels a running rebuild and proceeds (deploy-twin.sh), so run this when no
# release is rolling out. It waits by the clock (REBUILD_MINUTES, default 240: prod's Dec 6 semantic rebuild of 574k raw
# events took 174 minutes on S0). Needs TWIN_URL and TWIN_API_KEY. Secrets are never echoed.
set -euo pipefail
exec 3>&1  # the job log, for reports printed inside captured functions
: "${TWIN_URL:?}" "${TWIN_API_KEY:?}"
TWIN_URL="${TWIN_URL%/}"
OP="${1:-status}"
K="X-Twin-Key: ${TWIN_API_KEY}"
get() { curl -fsS -m 120 --retry 5 --retry-all-errors --retry-delay 15 "$@"; }
legacy() { (get -H "$K" "${TWIN_URL}/api/admin/rebuild/semantics" || echo '{}') | jq -r '.legacyJournalRows // "unknown"'; }
settle() {
  for _ in $(seq 1 60); do
    if get -H "$K" "${TWIN_URL}/api/intake" | jq -e '.depth == 0 and .capturedTotal == .processedTotal' >/dev/null; then return 0; fi
    sleep 5
  done
}
rebuild() {
  local previous="$1" force="$2" status=""
  get -X POST -H "$K" "${TWIN_URL}/api/admin/rebuild?wait=false${force}" >/dev/null
  local deadline=$(( $(date +%s) + ${REBUILD_MINUTES:-240} * 60 )) next=0
  while :; do
    status=$(get -H "$K" "${TWIN_URL}/api/admin/rebuild/status")
    if echo "$status" | jq -e --arg p "$previous" '.running == false and ((.lastReport != null and .lastReport.startedAt != $p) or .lastError != null)' >/dev/null; then break; fi
    if [ "$(date +%s)" -ge "$deadline" ]; then echo "Rebuild did not finish within ${REBUILD_MINUTES:-240} minutes (still running server-side; cancel with: $0 cancel)" >&2; exit 1; fi
    if [ "$(date +%s)" -ge "$next" ]; then echo "$status" | jq -c '{phase, rawEventsReplayedSoFar}' >&3; next=$(( $(date +%s) + 600 )); fi
    sleep 15
  done
  echo "$status" | jq -c '{lastError, report: (.lastReport | {startedAt, finishedAt, swapped, identical, readModelsIdentical, rawEventsReplayed, rawEventsFailed, journalEventsCleared, journalEventsRebuilt, stepSeconds, differences})}' >&3
  printf '%s' "$status"
}
captured() { get -H "$K" "${TWIN_URL}/api/intake" | jq -r .capturedTotal; }
# A pass that differs only because live events were captured while it ran is repeated once intake settles, up to
# REBUILD_ATTEMPTS times. One that differs with no live event in between, has failed raw events or errors fails at once.
pass() {
  local name="$1" previous="$2" check="$3" force="${4:-}" before after status
  for attempt in $(seq 1 "${REBUILD_ATTEMPTS:-3}"); do
    before=$(captured); status=$(rebuild "$previous" "$force"); after=$(captured)
    if echo "$status" | jq -e "$check" >/dev/null; then printf '%s' "$status"; return 0; fi
    if ! echo "$status" | jq -e '.lastError == null and .lastReport.rawEventsFailed == 0' >/dev/null || [ "$before" = "$after" ] || [ "$attempt" -eq "${REBUILD_ATTEMPTS:-3}" ]; then
      echo "Rebuild ${name} failed (attempt ${attempt}; live events captured during it: $((after - before)))" >&2; return 1
    fi
    echo "Rebuild ${name} differed while $((after - before)) live events arrived; settling intake and repeating" >&3
    previous=$(echo "$status" | jq -r '.lastReport.startedAt // ""')
    settle
  done
}

case "$OP" in
  status)
    get -H "$K" "${TWIN_URL}/api/admin/rebuild/status" | jq -c '{running, phase, startedAt, rawEventsReplayedSoFar, lastError, last: (.lastReport // {} | {startedAt, finishedAt, swapped, identical, readModelsIdentical, rawEventsReplayed})}'
    echo "Journal rows from before ADR-055: $(legacy)"
    ;;
  cancel)
    get -X POST -H "$K" "${TWIN_URL}/api/admin/rebuild/cancel" | jq -c .
    ;;
  semantic)
    LEGACY=$(legacy)
    if [ "$LEGACY" = "0" ] && [ "${FORCE:-false}" != "true" ]; then echo "No journal rows predate ADR-055; nothing to do (FORCE=true rebuilds anyway)."; exit 0; fi
    echo "== Semantic rebuild: ${LEGACY} journal rows predate ADR-055; one forced rebuild"
    pass "semantic" "" '.lastError == null and .lastReport.swapped == true and .lastReport.rawEventsFailed == 0' "&force=true" >/dev/null \
      || { echo "Forced semantic rebuild did not swap cleanly" >&2; exit 1; }
    echo "Semantic rebuild swapped; journal rows from before ADR-055 now: $(legacy)"
    ;;
  full)
    if [ "$(legacy)" != "0" ]; then echo "Journal rows predate ADR-055: run '$0 semantic' first" >&2; exit 1; fi
    echo "== Full rebuild from raw events, twice"
    FIRST=$(pass "pass 1" "" '.lastError == null and .lastReport.swapped == true and .lastReport.readModelsIdentical == true and .lastReport.rawEventsFailed == 0') \
      || { echo "Rebuild pass 1 did not reproduce identical read models" >&2; exit 1; }
    SECOND=$(pass "pass 2" "$(echo "$FIRST" | jq -r .lastReport.startedAt)" '.lastError == null and .lastReport.identical == true') \
      || { echo "Rebuild pass 2 was not identical" >&2; exit 1; }
    echo "Full rebuild passed: $(echo "$SECOND" | jq -r .lastReport.rawEventsReplayed) raw events replayed twice with identical results"
    ;;
  *) echo "usage: $0 status|semantic|full|cancel" >&2; exit 2 ;;
esac
