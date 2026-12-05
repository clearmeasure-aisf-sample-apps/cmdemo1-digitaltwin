#!/usr/bin/env python3
"""
Digital twin mirror system test (ADR-052).

Generates real stimuli across GitHub, Octopus and Azure, watches the real cmdemo1 platform for the activity happening
at the same time across every application, and asserts for each event, in each of the three twin instances
(tdd, uat, prod), that:
  (a) the raw event was caught (it is in that twin's journal),
  (b) the twin's model was updated (its read model / query API reflects it),
  (c) change chains link work item -> PR -> build -> release -> environment deployment,
  (d) isolation: a fact of one stage reaches only that stage's twin; stageless facts reach all three.
Per-event latency is the twin's ingestedAt minus the source's own timestamp.

Stimuli it creates (all reversible, all on the twin's own repository / Octopus project / Azure resources):
  * GitHub: an issue (opened, commented, closed) in cmdemo1-digitaltwin; a branch, a commit (push), a PR whose CI
    runs to completion with test results (workflow_run, workflow_job, check runs, build metrics), then the PR is closed
    and the branch deleted.
  * Octopus: a configuration change on the cmdemo1-digitaltwin project (description changed and restored); a
    redeployment of the twin's current release to tdd and to uat (queued, started, Sign-off interruption in uat,
    succeeded).
  * Azure: a tag added and removed on the twin's own Log Analytics workspace (Event Grid ResourceWrite).
Activity it observes (not caused by the test) in the same window, across every cmdemo1 application: every Octopus
audit event in Spaces-355, and every GitHub workflow run, PR and issue opened in the cmdemo1-* repositories.

Credentials come from the environment and are never printed:
  TWIN_<ENV>_URL / TWIN_<ENV>_KEY (else read from the Container App with the az CLI), GH_TOKEN (else `gh auth token`),
  OCTOPUS_API_KEY or OCTOPUS_API_KEY_FILE. Azure stimuli need an az CLI session.

Usage:
  python3 tests/system/twin_mirror_system_test.py --out out/system-test        # everything
  python3 tests/system/twin_mirror_system_test.py --skip pr,deploy             # quicker run
  python3 tests/system/twin_mirror_system_test.py --passive-only --window-minutes 60
Exit code 0 only when every check passed.
"""
from __future__ import annotations

import argparse
import datetime as dt
import json
import os
import subprocess
import sys
import threading
import time
import urllib.error
import urllib.parse
import urllib.request
import uuid
from concurrent.futures import ThreadPoolExecutor
from dataclasses import dataclass, field
from typing import Callable, Optional

ORG = "clearmeasure-aisf-sample-apps"
SANDBOX_REPO = "cmdemo1-digitaltwin"
OCTOPUS_URL = os.environ.get("OCTOPUS_URL", "https://clearmeasure.octopus.app").rstrip("/")
SPACE = os.environ.get("TWIN_OCTOPUS_SPACE", "Spaces-355")
TWIN_PROJECT_SLUG = "cmdemo1-digitaltwin"
RESOURCE_GROUP = os.environ.get("TWIN_RESOURCE_GROUP", "rg-cmdemo1-nonprod")
STAGES = ["tdd", "uat", "prod"]
APPS = {"tdd": "ca-cmdemo1-twin-tdd", "uat": "ca-cmdemo1-twin-uat", "prod": "ca-cmdemo1-twin"}
# Octopus categories the twin's subscription leaves out (scripts/register-hooks.sh) and noise it drops on purpose.
UNSUBSCRIBED_PREFIXES = ("Login", "License", "UsageDeclaration", "ApiKey", "Certificate", "SigningKey", "McpOAuth")
NOISE_MESSAGES = ("Ran task Process subscriptions", "ServerTaskProcessExecution")

LOCK = threading.Lock()


def log(msg: str) -> None:
    with LOCK:
        print(f"{dt.datetime.now().strftime('%H:%M:%S')} {msg}", flush=True)


def utcnow() -> dt.datetime:
    return dt.datetime.now(dt.timezone.utc)


def iso(t: dt.datetime) -> str:
    return t.astimezone(dt.timezone.utc).strftime("%Y-%m-%dT%H:%M:%S.%fZ")


def parse_time(s: Optional[str]) -> Optional[dt.datetime]:
    if not s:
        return None
    s = s.replace("Z", "+00:00")
    if "." in s:
        head, rest = s.split(".", 1)
        frac = "".join(ch for ch in rest if ch.isdigit())
        tz = rest[len(frac):]
        s = f"{head}.{frac[:6].ljust(6, '0')}{tz}"
    t = dt.datetime.fromisoformat(s)
    return t if t.tzinfo else t.replace(tzinfo=dt.timezone.utc)


def http(method: str, url: str, headers: dict, body=None, timeout: int = 120, retries: int = 4):
    data = None
    if body is not None:
        data = json.dumps(body).encode()
        headers = {**headers, "Content-Type": "application/json"}
    last = None
    for attempt in range(retries):
        req = urllib.request.Request(url, data=data, method=method, headers=headers)
        try:
            with urllib.request.urlopen(req, timeout=timeout) as resp:
                raw = resp.read()
                return resp.status, (json.loads(raw) if raw and raw.strip()[:1] in (b"{", b"[") else raw.decode(errors="replace"))
        except urllib.error.HTTPError as e:
            raw = e.read().decode(errors="replace")
            if e.code in (429, 500, 502, 503, 504) and attempt < retries - 1:
                last = f"HTTP {e.code}"
                time.sleep(10 * (attempt + 1))
                continue
            return e.code, raw[:500]
        except (urllib.error.URLError, TimeoutError, ConnectionError) as e:
            last = str(e)
            time.sleep(10 * (attempt + 1))
    return 0, last


# ---------------------------------------------------------------------------------------------------------------- clients

class Twin:
    def __init__(self, stage: str, url: str, key: str):
        self.stage, self.url, self._key = stage, url.rstrip("/"), key

    def get(self, path: str, timeout: int = 120):
        status, body = http("GET", self.url + path, {"X-Twin-Key": self._key, "Accept": "application/json"}, timeout=timeout)
        if status != 200:
            raise RuntimeError(f"{self.stage} twin GET {path.split('?')[0]} -> {status}: {str(body)[:200]}")
        return body

    def events(self, since: dt.datetime, source: Optional[str] = None, page: int = 500, max_pages: int = 60) -> list:
        """Every journal event since `since`. The API answers newest first and caps a page at 500, so this pages back
        with `until` = the oldest occurredAt seen (inclusive, deduplicated by id) until it passes `since`."""
        seen, out, until = set(), [], None
        for _ in range(max_pages):
            q = {"since": iso(since), "limit": str(page)}
            if source:
                q["source"] = source
            if until:
                q["until"] = until
            batch = self.get("/api/events?" + urllib.parse.urlencode(q))
            batch = batch.get("items", batch) if isinstance(batch, dict) else batch
            fresh = [e for e in batch if e.get("id") not in seen]
            for e in fresh:
                seen.add(e.get("id"))
            out.extend(fresh)
            if len(batch) < page or not fresh:
                break
            until = min(e["occurredAt"] for e in batch)
        return out


class GitHub:
    def __init__(self, token: str):
        self._h = {"Authorization": f"Bearer {token}", "Accept": "application/vnd.github+json", "X-GitHub-Api-Version": "2022-11-28"}

    def call(self, method: str, path: str, body=None, ok=(200, 201, 204)):
        status, data = http(method, "https://api.github.com" + path, self._h, body)
        if status not in ok:
            raise RuntimeError(f"GitHub {method} {path} -> {status}: {str(data)[:300]}")
        return data


class Octopus:
    def __init__(self, key: str):
        self._h = {"X-Octopus-ApiKey": key, "Accept": "application/json"}

    def call(self, method: str, path: str, body=None, ok=(200, 201)):
        url = f"{OCTOPUS_URL}/api/{SPACE}/{path}" if not path.startswith("/") else OCTOPUS_URL + path
        status, data = http(method, url, self._h, body)
        if status not in ok:
            raise RuntimeError(f"Octopus {method} {path} -> {status}: {str(data)[:300]}")
        return data


# ---------------------------------------------------------------------------------------------------------- expectations

@dataclass
class Expectation:
    label: str                      # what happened, e.g. "GitHub issue opened"
    category: str                   # GitHub / Octopus / Azure
    origin: str                     # "stimulus" (made by the test) or "observed" (real platform activity)
    source_time: dt.datetime        # the source's own timestamp
    match: Callable[[dict], bool]   # matches a twin journal event
    source: str                     # twin journal source filter: GitHub / Octopus / Azure
    expected_in: set                # stages whose twin must catch it
    forbidden_in: set = field(default_factory=set)  # stages whose twin must not
    model_check: Optional[Callable[[Twin], tuple]] = None   # (ok, detail) once caught
    stage_of_fact: Optional[str] = None
    key: Optional[str] = None                        # source idempotency key, when known
    found: dict = field(default_factory=dict)        # stage -> journal event
    model: dict = field(default_factory=dict)        # stage -> (ok, detail)


class Run:
    def __init__(self, twins: dict, gh: Optional[GitHub], octo: Optional[Octopus], run_id: str):
        self.twins, self.gh, self.octo, self.run_id = twins, gh, octo, run_id
        self.started = utcnow()
        self.expectations: list[Expectation] = []
        self.notes: list[str] = []
        self.chain_results: list[dict] = []

    def expect(self, e: Expectation) -> None:
        with LOCK:
            self.expectations.append(e)

    def note(self, msg: str) -> None:
        log(msg)
        with LOCK:
            self.notes.append(msg)


def by_subject(subject: str, event_prefix: str = "", predicate: Optional[str] = None) -> Callable[[dict], bool]:
    def m(ev: dict) -> bool:
        return (ev.get("subjectId") == subject and ev.get("eventType", "").startswith(event_prefix)
                and (predicate is None or ev.get("predicate") == predicate))
    return m


def by_key(key: str) -> Callable[[dict], bool]:
    return lambda ev: ev.get("idempotencyKey") == key or ev.get("idempotencyKey", "").endswith("|" + key)


ALL = set(STAGES)


# --------------------------------------------------------------------------------------------------------------- stimuli

def stimulus_issue(run: Run) -> None:
    gh, repo = run.gh, SANDBOX_REPO
    issue = gh.call("POST", f"/repos/{ORG}/{repo}/issues", {
        "title": f"[twin system test {run.run_id}] issue stimulus",
        "body": "Created by tests/system/twin_mirror_system_test.py to prove every twin instance catches GitHub issue events. Closed by the test."})
    n, subject = issue["number"], f"{repo}#{issue['number']}"
    run.note(f"GitHub issue {subject} opened")
    run.expect(Expectation("GitHub issue opened", "GitHub", "stimulus", parse_time(issue["created_at"]),
                           by_subject(subject, "dev.cdevents.ticket.", "created"), "GitHub", ALL))
    time.sleep(5)
    comment = gh.call("POST", f"/repos/{ORG}/{repo}/issues/{n}/comments", {"body": f"twin system test {run.run_id}: comment stimulus"})
    run.expect(Expectation("GitHub issue comment", "GitHub", "stimulus", parse_time(comment["created_at"]),
                           lambda ev: ev.get("subjectId") == subject and ev.get("summary", "").find("Comment on") >= 0, "GitHub", ALL))
    time.sleep(5)
    closed = gh.call("PATCH", f"/repos/{ORG}/{repo}/issues/{n}", {"state": "closed", "state_reason": "completed"})

    def model(twin: Twin):
        items = twin.get("/api/workitems?limit=2000")
        item = next((w for w in items if w.get("id") == subject), None)
        return (item is not None and item.get("state") == "closed", f"work item {subject}: {item.get('state') if item else 'absent'}")
    run.expect(Expectation("GitHub issue closed", "GitHub", "stimulus", parse_time(closed["closed_at"]),
                           by_subject(subject, "dev.cdevents.ticket.", "closed"), "GitHub", ALL, model_check=model))


def stimulus_pr(run: Run, ci_timeout_min: int) -> None:
    gh, repo = run.gh, SANDBOX_REPO
    branch = f"twin-system-test/{run.run_id}"
    main_sha = gh.call("GET", f"/repos/{ORG}/{repo}/git/ref/heads/main")["object"]["sha"]
    gh.call("POST", f"/repos/{ORG}/{repo}/git/refs", {"ref": f"refs/heads/{branch}", "sha": main_sha})
    created_at = utcnow()
    run.expect(Expectation("GitHub branch created", "GitHub", "stimulus", created_at,
                           by_subject(f"{repo}:{branch}", "dev.cdevents.branch.", "created"), "GitHub", ALL))
    content = f"Twin system test {run.run_id} at {iso(utcnow())}. Deleted with its branch; never merged.\n"
    import base64
    put = gh.call("PUT", f"/repos/{ORG}/{repo}/contents/docs/system-test/{run.run_id}.md", {
        "message": f"Twin system test {run.run_id}: push stimulus", "branch": branch,
        "content": base64.b64encode(content.encode()).decode()})
    sha = put["commit"]["sha"]
    run.expect(Expectation("GitHub push", "GitHub", "stimulus", parse_time(put["commit"]["committer"]["date"]),
                           lambda ev: ev.get("eventType") == "dev.cdevents.repository.modified" and ev.get("subjectId", "").endswith(f"{repo}:{branch}"),
                           "GitHub", ALL))
    pr = gh.call("POST", f"/repos/{ORG}/{repo}/pulls", {
        "title": f"[twin system test {run.run_id}] PR stimulus (do not merge)", "head": branch, "base": "main",
        "body": "Opened by tests/system/twin_mirror_system_test.py. CI runs to completion, then the test closes it and deletes the branch."})
    n, subject = pr["number"], f"{repo}#{pr['number']}"
    run.note(f"GitHub PR {subject} opened on {branch} ({sha[:8]})")
    run.expect(Expectation("GitHub PR opened", "GitHub", "stimulus", parse_time(pr["created_at"]),
                           by_subject(subject, "dev.cdevents.change.", "created"), "GitHub", ALL))

    # CI on the PR: wait for the workflow run of this commit, then for it to complete.
    run_obj, deadline = None, time.time() + ci_timeout_min * 60
    while time.time() < deadline:
        runs = gh.call("GET", f"/repos/{ORG}/{repo}/actions/runs?head_sha={sha}&per_page=20").get("workflow_runs", [])
        runs = [r for r in runs if r.get("event") == "pull_request"] or runs
        if runs:
            run_obj = runs[0]
            if run_obj["status"] == "completed":
                break
        time.sleep(30)
    if not run_obj:
        run.note(f"No CI workflow run started for {sha[:8]} within {ci_timeout_min} min")
    else:
        rid = run_obj["id"]
        rsub = f"{repo}:run:{rid}"
        run.note(f"CI run {rid} {run_obj['status']} {run_obj.get('conclusion')}")
        run.expect(Expectation("GitHub workflow run started", "GitHub", "stimulus", parse_time(run_obj.get("run_started_at") or run_obj["created_at"]),
                               lambda ev, s=rsub: ev.get("subjectId") == s and ev.get("eventType") in ("dev.cdevents.pipelineRun.queued", "dev.cdevents.pipelineRun.started"),
                               "GitHub", ALL))
        jobs = gh.call("GET", f"/repos/{ORG}/{repo}/actions/runs/{rid}/jobs?per_page=50").get("jobs", [])
        if jobs:
            j = jobs[0]
            run.expect(Expectation("GitHub workflow job (taskRun)", "GitHub", "stimulus", parse_time(j.get("started_at") or j["created_at"]),
                                   lambda ev, s=f"{repo}:job:{j['id']}": ev.get("subjectId") == s, "GitHub", ALL))
        if run_obj["status"] == "completed":
            def run_model(twin: Twin, rid=rid, sha=sha):
                ex = twin.get("/api/explain?q=" + urllib.parse.quote(sha))
                runs_ = ex.get("pipelineRuns") or []
                hit = next((r for r in runs_ if str(rid) in json.dumps(r)), None)
                return (hit is not None, f"explain {sha[:8]}: {len(runs_)} run(s), {'run ' + str(rid) + ' ' + str(hit.get('status') or hit.get('conclusion')) if hit else 'run absent'}")
            run.expect(Expectation("GitHub workflow run completed", "GitHub", "stimulus", parse_time(run_obj["updated_at"]),
                                   lambda ev, s=rsub: ev.get("subjectId") == s and ev.get("eventType") == "dev.cdevents.pipelineRun.finished",
                                   "GitHub", ALL, model_check=run_model))
            run.expect(Expectation("GitHub check run completed (test results)", "GitHub", "stimulus", parse_time(run_obj["updated_at"]),
                                   lambda ev: ev.get("eventType") in ("dev.cdevents.build.finished", "dev.cdevents.taskRun.finished")
                                   and ev.get("subjectId", "").startswith(f"{repo}:") and ev.get("occurredAt", "") >= iso(created_at)[:19]
                                   and (sha in json.dumps(ev) or ev.get("correlationId") == f"sha:{sha}" or ev.get("subjectId", "").startswith(f"{repo}:job:")),
                                   "GitHub", ALL))
            run.expect(Expectation("GitHub build metrics reported", "GitHub", "stimulus", parse_time(run_obj["updated_at"]),
                                   lambda ev, r=rid: ev.get("eventType") == "twin.build.metrics.reported" and ev.get("subjectId", "").startswith(f"{repo}:metrics:{r}:"),
                                   "GitHub", ALL))
    closed = gh.call("PATCH", f"/repos/{ORG}/{repo}/pulls/{n}", {"state": "closed"})

    def pr_model(twin: Twin, subject=subject):
        ex = twin.get("/api/explain?q=" + str(n))  # explain resolves the PR number; the repo#N form with an encoded # does not match
        prs = ex.get("pullRequests") or []
        hit = next((p for p in prs if p.get("id") == subject or p.get("number") == n), None)
        return (hit is not None and str(hit.get("state")).lower() == "closed", f"PR read model {subject}: {hit.get('state') if hit else 'absent'}")
    run.expect(Expectation("GitHub PR closed", "GitHub", "stimulus", parse_time(closed.get("closed_at")) or utcnow(),
                           lambda ev, s=subject: ev.get("subjectId") == s and ev.get("eventType", "").startswith("dev.cdevents.change.") and ev.get("predicate") in ("abandoned", "closed", "merged", "updated")
                           and ev.get("occurredAt", "") >= (closed.get("closed_at") or "")[:19], "GitHub", ALL, model_check=pr_model))
    gh.call("DELETE", f"/repos/{ORG}/{repo}/git/refs/heads/{branch}", ok=(204,))
    run.expect(Expectation("GitHub branch deleted", "GitHub", "stimulus", utcnow(),
                           by_subject(f"{repo}:{branch}", "dev.cdevents.branch.", "deleted"), "GitHub", ALL))
    run.note(f"PR {subject} closed and {branch} deleted")


def octopus_events_regarding(octo: Octopus, doc_id: str, since: dt.datetime) -> list:
    items = octo.call("GET", f"events?regarding={doc_id}&from={urllib.parse.quote(iso(since))}&take=200").get("Items", [])
    return [e for e in items if parse_time(e["Occurred"]) >= since - dt.timedelta(seconds=5)]


def stimulus_octopus_config(run: Run) -> None:
    octo = run.octo
    project = octo.call("GET", f"projects/{TWIN_PROJECT_SLUG}")
    original = project.get("Description") or ""
    t0 = utcnow()
    changed = dict(project, Description=f"{original} [twin system test {run.run_id}]")
    octo.call("PUT", f"projects/{project['Id']}", changed)
    time.sleep(10)
    restored = octo.call("GET", f"projects/{project['Id']}")
    restored["Description"] = original
    octo.call("PUT", f"projects/{project['Id']}", restored)
    run.note(f"Octopus project {TWIN_PROJECT_SLUG} description changed and restored")
    time.sleep(10)
    evs = octopus_events_regarding(octo, project["Id"], t0)
    for e in evs:
        if e["Category"] not in ("Modified",):
            continue
        key = f"octopus:{e['Id']}"

        def model(twin: Twin, at=e["Occurred"]):
            changes = twin.get("/api/config-changes?" + urllib.parse.urlencode({"since": iso(t0 - dt.timedelta(seconds=5)), "limit": "200"}))
            hit = [c for c in changes if TWIN_PROJECT_SLUG in json.dumps(c) or "Digital Twin" in json.dumps(c) or c.get("kind") == "project"]
            return (len(hit) > 0, f"{len(hit)} config change(s) for the project since the stimulus")
        run.expect(Expectation("Octopus project configuration changed", "Octopus", "stimulus", parse_time(e["Occurred"]),
                               by_key(key), "Octopus", ALL, model_check=model, key=key))


def stimulus_octopus_deploy(run: Run, stage: str, env_ids: dict, timeout_min: int) -> None:
    octo = run.octo
    env_id = env_ids[stage]
    project = octo.call("GET", f"projects/{TWIN_PROJECT_SLUG}")
    dash = octo.call("GET", f"dashboard?projectId={project['Id']}")
    item = next((i for i in dash["Items"] if i["ProjectId"] == project["Id"] and i["EnvironmentId"] == env_id and i["State"] == "Success"), None)
    if not item:
        run.note(f"No successful twin release in {stage} to redeploy")
        return
    t0 = utcnow()
    dep = octo.call("POST", "deployments", {"ReleaseId": item["ReleaseId"], "EnvironmentId": env_id,
                                            "Comments": f"twin system test {run.run_id}: {stage} deployment stimulus"})
    dep_id, task_id = dep["Id"], dep["TaskId"]
    run.note(f"Octopus {TWIN_PROJECT_SLUG} {item['ReleaseVersion']} -> {stage}: {dep_id} ({task_id})")
    deadline, signed_off = time.time() + timeout_min * 60, False
    state = "Queued"
    while time.time() < deadline:
        task = octo.call("GET", f"tasks/{task_id}")
        state = task["State"]
        if task.get("IsCompleted"):
            break
        if task.get("HasPendingInterruptions") and not signed_off:
            time.sleep(90)  # the platform's auto-promote signs off twin releases; take over only if it does not
            pending = octo.call("GET", f"interruptions?regarding={task_id}&pendingOnly=true").get("Items", [])
            for intr in pending:
                octo.call("PUT", f"interruptions/{intr['Id']}/responsible", {})
                octo.call("POST", f"interruptions/{intr['Id']}/submit",
                          {"Instructions": None, "Notes": f"twin system test {run.run_id}: redeploy of the twin's own current {stage} release", "Result": "Proceed"})
                run.note(f"Signed off {intr['Id']} ({intr['Title']}) for {dep_id}")
            signed_off = True
        time.sleep(20)
    run.note(f"{dep_id} finished {state}")
    time.sleep(15)
    evs = octopus_events_regarding(octo, dep_id, t0) + [e for e in octopus_events_regarding(octo, task_id, t0)]
    seen = set()
    for e in sorted(evs, key=lambda x: x["Occurred"]):
        if e["Id"] in seen or e["Category"].startswith(UNSUBSCRIBED_PREFIXES) or any(n in e["Message"] for n in NOISE_MESSAGES):
            continue
        seen.add(e["Id"])
        label = f"Octopus {e['Category']} ({stage})"
        run.expect(Expectation(label, "Octopus", "stimulus", parse_time(e["Occurred"]), by_key(f"octopus:{e['Id']}"), "Octopus",
                               {stage}, ALL - {stage}, stage_of_fact=stage, key=f"octopus:{e['Id']}"))

    final = {"Success": "succeeded", "Failed": "failed", "Canceled": "cancelled", "TimedOut": "failed"}.get(state, state.lower())

    def model(twin: Twin, dep_id=dep_id, want=final):
        # The read model must show the deployment in the state Octopus finished it in (a failed deployment is a fact too).
        rows = twin.get(f"/api/deployments?stage={stage}&limit=200")
        hit = next((d for d in rows if d.get("deploymentId") == dep_id), None)
        got = str(hit.get("state")).lower() if hit else None
        return (got is not None and got.startswith(want[:5]), f"deployments[{stage}] {dep_id}: {got or 'absent'} (Octopus: {state})")

    def absent(twin: Twin, dep_id=dep_id):
        rows = twin.get("/api/deployments?limit=500")
        hit = next((d for d in rows if d.get("deploymentId") == dep_id), None)
        return (hit is None, f"{dep_id} {'absent' if hit is None else 'PRESENT as ' + str(hit.get('stageName'))} in deployments")
    run.expect(Expectation(f"Twin read model: {stage} deployment state", "Octopus", "stimulus", t0,
                           lambda ev, d=dep_id: d in (ev.get("subjectId"), ev.get("correlationId")) or ev.get("subjectId") == d,
                           "Octopus", {stage}, ALL - {stage}, model_check=model, stage_of_fact=stage))
    run.deploy_absence_checks = getattr(run, "deploy_absence_checks", []) + [(dep_id, stage, absent)]


def stimulus_azure(run: Run) -> None:
    ws = subprocess.run(["az", "resource", "show", "-g", RESOURCE_GROUP, "-n", "log-cmdemo1-twin", "--resource-type",
                         "Microsoft.OperationalInsights/workspaces", "--query", "id", "-o", "tsv"], capture_output=True, text=True)
    ws_id = ws.stdout.strip()
    if not ws_id:
        run.note("Azure stimulus skipped: twin workspace not found (no az session?)")
        return
    tag = f"twinSystemTest={run.run_id}"
    t0 = utcnow()
    subprocess.run(["az", "tag", "update", "--resource-id", ws_id, "--operation", "Merge", "--tags", tag, "--output", "none"], check=True)
    time.sleep(20)
    subprocess.run(["az", "tag", "update", "--resource-id", ws_id, "--operation", "Delete", "--tags", tag, "--output", "none"], check=True)
    run.note("Azure tag added and removed on log-cmdemo1-twin")
    run.expect(Expectation("Azure resource write (Event Grid)", "Azure", "stimulus", t0,
                           # Event Grid (webhook) lands as the CDEvent environment.modified; the resource-update fact itself comes from the poll.
                           lambda ev: ev.get("subjectId", "").endswith("log-cmdemo1-twin") and (
                               (ev.get("channel") == "Webhook" and ev.get("eventType") == "dev.cdevents.environment.modified")
                               or ev.get("eventType") == "twin.azure.resource.update"),
                           "Azure", ALL))


# --------------------------------------------------------------------------------------------------------- observations

def observe_octopus(run: Run, since: dt.datetime, until: dt.datetime, env_names: dict) -> None:
    """Every audit event in the space during the window, from every cmdemo1 project and the space itself."""
    items, skip = [], 0
    while True:
        page = run.octo.call("GET", f"events?from={urllib.parse.quote(iso(since))}&to={urllib.parse.quote(iso(until))}&take=200&skip={skip}")
        items += page.get("Items", [])
        if len(page.get("Items", [])) < 200 or skip > 2000:
            break
        skip += 200
    already = {x.key for x in run.expectations if x.key}   # stimulus events are reported once, as stimuli
    for e in items:
        if f"octopus:{e['Id']}" in already:
            continue
        if e["Category"].startswith(UNSUBSCRIBED_PREFIXES) or any(n in e["Message"] for n in NOISE_MESSAGES):
            continue
        if "OIDC token exchanged" in e["Message"] and "cmdemo1" not in e["Message"]:
            continue
        env_ids = [d for d in e.get("RelatedDocumentIds", []) if d.startswith("Environments-")]
        stage = env_names.get(env_ids[0]) if env_ids else None
        expected = {stage} if stage in STAGES else ALL
        forbidden = (ALL - {stage}) if stage in STAGES else set()
        project = next((d for d in e.get("RelatedDocumentIds", []) if d.startswith("Projects-")), None)
        run.expect(Expectation(f"Octopus {e['Category']} ({stage or 'no stage'})", "Octopus", "observed", parse_time(e["Occurred"]),
                               by_key(f"octopus:{e['Id']}"), "Octopus", expected, forbidden, stage_of_fact=stage, key=f"octopus:{e['Id']}"))


def observe_github(run: Run, since: dt.datetime) -> None:
    """Workflow runs, PRs and issues opened in every cmdemo1 repository during the window (all applications)."""
    # The organization holds many other repositories: take the cmdemo1-* ones pushed most recently.
    repos = [r["name"] for r in run.gh.call("GET", f"/orgs/{ORG}/repos?per_page=100&type=all&sort=pushed&direction=desc")
             if r["name"].startswith("cmdemo1-") and not r.get("archived")]
    stamp = since.strftime("%Y-%m-%dT%H:%M:%SZ")
    for repo in repos:
        runs = run.gh.call("GET", f"/repos/{ORG}/{repo}/actions/runs?created=%3E%3D{stamp}&per_page=50").get("workflow_runs", [])
        for r in runs:
            if r["head_branch"] and r["head_branch"].startswith("twin-system-test/"):
                continue
            sub = f"{repo}:run:{r['id']}"
            run.expect(Expectation("GitHub workflow run (observed)", "GitHub", "observed", parse_time(r["created_at"]),
                                   lambda ev, s=sub: ev.get("subjectId") == s and ev.get("eventType", "").startswith("dev.cdevents.pipelineRun."), "GitHub", ALL))
        issues = run.gh.call("GET", f"/repos/{ORG}/{repo}/issues?state=all&since={stamp}&per_page=50&sort=created&direction=desc")
        for i in issues:
            created = parse_time(i["created_at"])
            if created < since or "[twin system test" in i["title"]:
                continue
            sub = f"{repo}#{i['number']}"
            if "pull_request" in i:
                run.expect(Expectation("GitHub PR opened (observed)", "GitHub", "observed", created,
                                       by_subject(sub, "dev.cdevents.change.", "created"), "GitHub", ALL))
            else:
                run.expect(Expectation("GitHub issue opened (observed)", "GitHub", "observed", created,
                                       by_subject(sub, "dev.cdevents.ticket.", "created"), "GitHub", ALL))


def check_change_chains(run: Run, since: dt.datetime, env_names: dict) -> None:
    """(c) Each cmdemo1 deployment in the window: its stage's twin links work item/PR -> build -> RC -> release -> that stage;
    the other twins' chains for the same version show no deployment to that stage."""
    deps = run.octo.call("GET", "deployments?take=100").get("Items", [])
    picked = [d for d in deps if parse_time(d["Created"]) >= since - dt.timedelta(hours=6) and d["ProjectId"] != run.twin_project_id][:6]
    if not picked:
        # No app deployment in the window: use the most recent deployment of each stage.
        seen = set()
        for d in deps:
            st = env_names.get(d["EnvironmentId"])
            if d["ProjectId"] != run.twin_project_id and st in STAGES and st not in seen:
                picked.append(d)
                seen.add(st)
    for d in picked:
        stage = env_names.get(d["EnvironmentId"])
        release = run.octo.call("GET", f"releases/{d['ReleaseId']}")
        version = release["Version"]
        for st, twin in run.twins.items():
            try:
                res = twin.get("/api/change-chains?" + urllib.parse.urlencode({"q": version, "limit": "5"}))
            except RuntimeError as ex:
                run.chain_results.append({"version": version, "deployment": d["Id"], "stage": stage, "twin": st, "ok": False, "detail": str(ex)})
                continue
            chain = next((c for c in res.get("chains", []) if c.get("version") == version), None)
            if not chain:
                run.chain_results.append({"version": version, "deployment": d["Id"], "stage": stage, "twin": st, "ok": False, "detail": "no chain"})
                continue
            stages = {s["kind"].lower(): s for s in chain["stages"]}
            linked = [k for k in ("workitem", "pullrequest", "build", "releasecandidate", "octopusrelease") if stages.get(k, {}).get("status") not in (None, "Pending", "Skipped")]
            env_stage = stages.get(stage, {})
            has_dep = env_stage.get("reference") == d["Id"]
            if st == stage:
                # Deployables whose pipeline publishes no build check (cmdemo1-system) link the PR straight to the release candidate.
                ok = has_dep and "octopusrelease" in linked and ("build" in linked or "releasecandidate" in linked)
                detail = f"{'linked ' + '>'.join(linked) + ' > ' + stage + ' ' + str(env_stage.get('status'))}"
            else:
                ok = not has_dep
                detail = f"{stage} deployment {'ABSENT (isolated)' if not has_dep else 'PRESENT (leak)'}; chain shows {', '.join(k for k in STAGES if stages.get(k, {}).get('reference'))}"
            run.chain_results.append({"version": version, "deployment": d["Id"], "stage": stage, "twin": st, "ok": ok, "detail": detail,
                                      "chain": chain.get("chainId")})


# ---------------------------------------------------------------------------------------------------------------- waiter

def resolve(run: Run, timeout_s: int, model_timeout_s: int) -> None:
    """Polls the three twins until every expectation is caught where expected (or times out), then checks models and leaks."""
    since = run.started - dt.timedelta(minutes=2)
    end = time.time() + timeout_s
    while True:
        pending = [(x, st) for x in run.expectations for st in x.expected_in if st not in x.found]
        if not pending or time.time() > end:
            break
        for st, twin in run.twins.items():
            for source in sorted({x.source for x, s in pending if s == st}):
                try:
                    evs = twin.events(min(since, min(x.source_time for x, s in pending if s == st) - dt.timedelta(minutes=2)), source)
                except RuntimeError as ex:
                    log(f"  {ex}")
                    continue
                for x, s in pending:
                    if s != st or x.source != source or st in x.found:
                        continue
                    hit = next((ev for ev in sorted(evs, key=lambda e: e.get("ingestedAt", "")) if x.match(ev)), None)
                    if hit:
                        x.found[st] = hit
        left = len([1 for x in run.expectations for st in x.expected_in if st not in x.found])
        log(f"  waiting: {left} expected catches outstanding")
        if left:
            time.sleep(20)
    # Leak checks: forbidden twins must not hold the fact.
    for st, twin in run.twins.items():
        for source in sorted({x.source for x in run.expectations if st in x.forbidden_in}):
            evs = twin.events(since - dt.timedelta(hours=1), source)
            for x in run.expectations:
                if st in x.forbidden_in and x.source == source:
                    hit = next((ev for ev in evs if x.match(ev)), None)
                    if hit:
                        x.found[st] = hit
    # Model checks (retry: read models follow the journal through follow-up refreshes).
    mend = time.time() + model_timeout_s
    while True:
        todo = [(x, st) for x in run.expectations if x.model_check for st in x.expected_in if st in x.found and not x.model.get(st, (False,))[0]]
        if not todo or time.time() > mend:
            break
        for x, st in todo:
            try:
                x.model[st] = x.model_check(run.twins[st])
            except Exception as ex:  # noqa: BLE001
                x.model[st] = (False, str(ex)[:200])
        if [1 for x, st in todo if not x.model[st][0]]:
            time.sleep(30)
    for dep_id, stage, absent in getattr(run, "deploy_absence_checks", []):
        for st in ALL - {stage}:
            run.chain_results.append({"version": "-", "deployment": dep_id, "stage": stage, "twin": st,
                                      "ok": absent(run.twins[st])[0], "detail": "read-model isolation: " + absent(run.twins[st])[1]})


# ---------------------------------------------------------------------------------------------------------------- report

def report(run: Run, out_dir: str, twins_meta: dict) -> bool:
    os.makedirs(out_dir, exist_ok=True)
    rows, ok_all = [], True
    for x in sorted(run.expectations, key=lambda e: (e.origin, e.category, e.source_time)):
        for st in STAGES:
            want = "catch" if st in x.expected_in else "absent" if st in x.forbidden_in else None
            if not want:
                continue
            ev = x.found.get(st)
            if want == "catch":
                caught = ev is not None
                lat = (parse_time(ev["ingestedAt"]) - x.source_time).total_seconds() if ev else None
                m = x.model.get(st)
                model_ok = None if not x.model_check else (m[0] if m else False)
                ok = caught and (model_ok in (None, True))
                rows.append({"event": x.label, "origin": x.origin, "category": x.category, "factStage": x.stage_of_fact or "-",
                             "twin": st, "expect": "caught", "caught": caught, "modelUpdated": model_ok, "latencySeconds": round(lat, 1) if lat is not None else None,
                             "channel": ev.get("channel") if ev else None, "ok": ok, "detail": (m[1] if m else "") if x.model_check else (ev.get("idempotencyKey") if ev else "not in journal")})
            else:
                ok = ev is None
                rows.append({"event": x.label, "origin": x.origin, "category": x.category, "factStage": x.stage_of_fact or "-",
                             "twin": st, "expect": "absent", "caught": ev is not None, "modelUpdated": None, "latencySeconds": None,
                             "channel": ev.get("channel") if ev else None, "ok": ok,
                             "detail": "isolated" if ok else f"LEAK: {ev.get('idempotencyKey')} stage={ev.get('stageName')} summary={ev.get('summary', '')[:90]}"})
            ok_all &= ok
    for c in run.chain_results:
        ok_all &= c["ok"]
    summary = {"runId": run.run_id, "startedAt": iso(run.started), "finishedAt": iso(utcnow()), "twins": twins_meta,
               "checks": len(rows) + len(run.chain_results), "failed": len([r for r in rows if not r["ok"]]) + len([c for c in run.chain_results if not c["ok"]]),
               "rows": rows, "changeChains": run.chain_results, "notes": run.notes}
    with open(os.path.join(out_dir, f"results-{run.run_id}.json"), "w") as f:
        json.dump(summary, f, indent=2, default=str)
    lines = [f"# Twin mirror system test {run.run_id}", "",
             f"Window {iso(run.started)} to {summary['finishedAt']}. Checks: {summary['checks']}, failed: {summary['failed']}.", "",
             "| Twin | Version | Mirrors |", "|---|---|---|"]
    lines += [f"| {st} | {m.get('version')} | {m.get('mirrorStage')} |" for st, m in twins_meta.items()]
    # Aggregate per event label / twin.
    lines += ["", "## Per event", "", "| Event | Origin | Fact stage | Twin | Expect | Count | Pass | Model updated | Latency p50 / max (s) |", "|---|---|---|---|---|---|---|---|---|"]
    groups: dict = {}
    for r in rows:
        groups.setdefault((r["event"], r["origin"], r["factStage"], r["twin"], r["expect"]), []).append(r)
    for (ev, origin, fst, st, exp), rs in sorted(groups.items()):
        lats = sorted(r["latencySeconds"] for r in rs if r["latencySeconds"] is not None)
        p50 = lats[len(lats) // 2] if lats else None
        models = [r["modelUpdated"] for r in rs if r["modelUpdated"] is not None]
        lines.append(f"| {ev} | {origin} | {fst} | {st} | {exp} | {len(rs)} | {len([r for r in rs if r['ok']])}/{len(rs)} | "
                     f"{(str(len([m for m in models if m])) + '/' + str(len(models))) if models else '-'} | {p50 if p50 is not None else '-'} / {lats[-1] if lats else '-'} |")
    lines += ["", "## Change chains and read-model isolation", "", "| Deployment | Version | Fact stage | Twin | Pass | Detail |", "|---|---|---|---|---|---|"]
    lines += [f"| {c['deployment']} | {c['version']} | {c['stage']} | {c['twin']} | {'yes' if c['ok'] else 'NO'} | {c['detail']} |" for c in run.chain_results]
    fails = [r for r in rows if not r["ok"]]
    if fails:
        lines += ["", "## Failures", ""] + [f"- {r['event']} ({r['origin']}) in {r['twin']} twin, expected {r['expect']}: {r['detail']}" for r in fails[:80]]
    lines += ["", "## Notes", ""] + [f"- {n}" for n in run.notes]
    with open(os.path.join(out_dir, f"results-{run.run_id}.md"), "w") as f:
        f.write("\n".join(lines) + "\n")
    print("\n".join(lines))
    return ok_all


# ------------------------------------------------------------------------------------------------------------------ main

def az(*args: str) -> str:
    return subprocess.run(["az", *args], capture_output=True, text=True).stdout.strip()


def load_twins() -> dict:
    twins = {}
    for st in STAGES:
        url = os.environ.get(f"TWIN_{st.upper()}_URL") or ("https://" + az("containerapp", "show", "-n", APPS[st], "-g", RESOURCE_GROUP, "--query", "properties.configuration.ingress.fqdn", "-o", "tsv"))
        key = os.environ.get(f"TWIN_{st.upper()}_KEY") or az("containerapp", "secret", "show", "-n", APPS[st], "-g", RESOURCE_GROUP, "--secret-name", "twin-api-key", "--query", "value", "-o", "tsv")
        if not key:
            raise SystemExit(f"No API key for the {st} twin (TWIN_{st.upper()}_KEY or an az session)")
        twins[st] = Twin(st, url, key)
    return twins


def main() -> int:
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--out", default="out/system-test")
    ap.add_argument("--skip", default="", help="comma list of stimuli to skip: issue,pr,config,deploy,azure")
    ap.add_argument("--passive-only", action="store_true", help="no stimuli: only check real platform activity")
    ap.add_argument("--window-minutes", type=int, default=0, help="also observe activity this many minutes before the start")
    ap.add_argument("--catch-timeout", type=int, default=900, help="seconds to wait for every expected catch")
    ap.add_argument("--model-timeout", type=int, default=600)
    ap.add_argument("--ci-timeout", type=int, default=30, help="minutes to wait for the PR's CI run")
    ap.add_argument("--deploy-timeout", type=int, default=40, help="minutes to wait for each twin redeployment")
    args = ap.parse_args()
    skip = {s.strip() for s in args.skip.split(",") if s.strip()}

    twins = load_twins()
    token = os.environ.get("GH_TOKEN") or subprocess.run(["gh", "auth", "token"], capture_output=True, text=True).stdout.strip()
    okey = os.environ.get("OCTOPUS_API_KEY") or (open(os.environ["OCTOPUS_API_KEY_FILE"]).read().strip() if os.environ.get("OCTOPUS_API_KEY_FILE") else "")
    gh, octo = GitHub(token), Octopus(okey)
    run = Run(twins, gh, octo, utcnow().strftime("%Y%m%d-%H%M%S") + "-" + uuid.uuid4().hex[:4])
    if args.window_minutes:
        run.started = utcnow() - dt.timedelta(minutes=args.window_minutes)

    meta = {}
    for st, t in twins.items():
        h = http("GET", t.url + "/health", {}, timeout=180)[1]
        intake = http("GET", t.url + "/api/intake/status", {}, timeout=180)[1]
        meta[st] = {"url": t.url, "version": h.get("version") if isinstance(h, dict) else None,
                    "mirrorStage": h.get("mirrorStage") if isinstance(h, dict) else None,
                    "intakeDepth": intake.get("depth") if isinstance(intake, dict) else None,
                    "deadLetters": intake.get("deadLetterCount") if isinstance(intake, dict) else None}
        log(f"{st} twin {meta[st]}")
        if meta[st]["mirrorStage"] != st:
            run.note(f"PRECONDITION: the {st} twin mirrors {meta[st]['mirrorStage']!r}, not {st!r} (ADR-052 not deployed?)")

    env_names = {e["Id"]: e["Name"] for e in octo.call("GET", "environments/all")}
    env_ids = {v: k for k, v in env_names.items()}
    run.twin_project_id = octo.call("GET", f"projects/{TWIN_PROJECT_SLUG}")["Id"]

    if not args.passive_only:
        jobs = []
        with ThreadPoolExecutor(max_workers=8) as pool:
            if "issue" not in skip:
                jobs.append(pool.submit(stimulus_issue, run))
            if "pr" not in skip:
                jobs.append(pool.submit(stimulus_pr, run, args.ci_timeout))
            if "config" not in skip:
                jobs.append(pool.submit(stimulus_octopus_config, run))
            if "azure" not in skip:
                jobs.append(pool.submit(stimulus_azure, run))
            if "deploy" not in skip:
                for st in ("tdd", "uat"):
                    jobs.append(pool.submit(stimulus_octopus_deploy, run, st, env_ids, args.deploy_timeout))
            for j in jobs:
                try:
                    j.result()
                except Exception as ex:  # noqa: BLE001
                    run.note(f"STIMULUS ERROR: {ex}")
    until = utcnow()
    observe_octopus(run, run.started, until, env_names)
    observe_github(run, run.started)
    log(f"{len(run.expectations)} expectations; waiting for the twins")
    resolve(run, args.catch_timeout, args.model_timeout)
    check_change_chains(run, run.started, env_names)
    return 0 if report(run, args.out, meta) else 1


if __name__ == "__main__":
    sys.exit(main())
