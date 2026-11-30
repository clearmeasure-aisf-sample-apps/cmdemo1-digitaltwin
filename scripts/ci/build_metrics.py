#!/usr/bin/env python3
"""Publish one build step's numbers as a named check run under the twin's build-step metrics convention.

Convention (docs/build-step-metrics.md in cmdemo1-digitaltwin, #83): a check run named "metrics / <step>" whose output
summary carries the marker <!-- twin-build-metrics/v1 --> and one fenced json block. The digital twin reads it from the
check_run webhook; any repository that publishes this way gets build-step metrics with no twin code change.

Reports, never gates: the build's own jobs stay the gates. The script exits 0 when its inputs are missing (the step did
not run) or the check cannot be written (a fork PR's read-only token), so it cannot break a build. Needs only the job's
GITHUB_TOKEN with `checks: write`; no other credential.

  build_metrics.py tests        --step unit-tests --suite unit --trx 'build/test/UnitTests/**/*.trx'
  build_metrics.py coverage     --step coverage --cobertura 'TestResults/**/coverage.cobertura.xml' [--baseline coverage-baseline.json]
  build_metrics.py warnings     --step warnings --log build/compile.log [--warnings-as-errors]
  build_metrics.py architecture --step architecture --trx '...' --class-contains .Architecture.
  build_metrics.py findings     --step security-scan --category security --tool CodeQL --sarif 'codeql/*.sarif'

Environment: GITHUB_TOKEN, GITHUB_REPOSITORY, GITHUB_RUN_ID, GITHUB_RUN_ATTEMPT, HEAD_SHA (default GITHUB_SHA),
GITHUB_API_URL, GITHUB_STEP_SUMMARY. --dry-run prints the check instead of writing it.
"""
import argparse
import glob
import json
import os
import re
import sys
import urllib.request
import xml.etree.ElementTree as ET

MARKER = "<!-- twin-build-metrics/v1 -->"
SCHEMA = "twin-build-metrics/v1"
TRX_NS = "{http://microsoft.com/schemas/VisualStudio/TeamTest/2010}"


def files(pattern):
    return sorted(f for p in pattern for f in glob.glob(p, recursive=True) if os.path.isfile(f))


def tests_metrics(args):
    trx = files(args.trx)
    if not trx:
        return None
    passed = failed = skipped = 0
    for f in trx:
        counters = ET.parse(f).getroot().find(f"{TRX_NS}ResultSummary/{TRX_NS}Counters")
        if counters is None:
            continue
        n = lambda k: int(counters.get(k, 0) or 0)  # noqa: E731
        passed += n("passed")
        failed += n("failed") + n("error") + n("timeout") + n("aborted")
        skipped += n("notExecuted") + n("inconclusive")
    return {"suite": args.suite, "tests": {"passed": passed, "failed": failed, "skipped": skipped}}, failed == 0


def architecture_metrics(args):
    trx = files(args.trx)
    if not trx:
        return None
    rules = violations = 0  # rules: architecture rule checks (test cases) that ran
    for f in trx:
        root = ET.parse(f).getroot()
        classes = {}
        for test in root.iter(f"{TRX_NS}UnitTest"):
            method = test.find(f"{TRX_NS}TestMethod")
            if method is not None:
                classes[test.get("id")] = method.get("className", "")
        for result in root.iter(f"{TRX_NS}UnitTestResult"):
            if args.class_contains in classes.get(result.get("testId"), ""):
                rules += 1
                if result.get("outcome") in ("Failed", "Error", "Timeout", "Aborted"):
                    violations += 1
    if rules == 0:
        return None
    return {"architecture": {"violations": violations, "rules": rules}}, violations == 0


def coverage_metrics(args):
    # Same arithmetic as the standard's G5 gate (std-coverage-gate): summed lines-covered / lines-valid.
    reports = files(args.cobertura)
    covered = valid = 0
    for f in reports:
        root = ET.parse(f).getroot()
        covered += int(root.get("lines-covered", 0) or 0)
        valid += int(root.get("lines-valid", 0) or 0)
    if not reports or valid == 0:
        return None
    line = round(100.0 * covered / valid, 2)
    baseline = None
    if args.baseline and args.baseline != "n/a" and os.path.isfile(args.baseline):
        with open(args.baseline, encoding="utf-8") as b:
            baseline = round(100.0 * float(json.load(b)["lineRate"]), 2)
    return {"coverage": {"linePercent": line, "baselinePercent": baseline}}, baseline is None or line + 1e-9 >= baseline


DIAGNOSTIC = re.compile(r":\s+(warning|error)\s+([A-Z]+[0-9]+)\s*:", re.IGNORECASE)


def warnings_metrics(args):
    if not os.path.isfile(args.log):
        return None
    seen = set()
    with open(args.log, encoding="utf-8", errors="replace") as log:
        for raw in log:
            m = DIAGNOSTIC.search(raw)
            if m:
                # MSBuild repeats a diagnostic per project reference; count each distinct line once.
                seen.add(raw.strip().split(" [")[0])
    count = len(seen)
    return {"warnings": {"count": count, "warningsAsErrors": args.warnings_as_errors}}, count == 0


def severity(rule, result):
    props = (rule or {}).get("properties", {}) or {}
    score = props.get("security-severity")
    if score is not None:
        try:
            s = float(score)
        except ValueError:
            s = -1
        if 0 <= s < 0.1:
            return None  # CVSS 0: no severity, not a finding
        if s >= 9:
            return "critical"
        if s >= 7:
            return "high"
        if s >= 4:
            return "medium"
        if s >= 0:
            return "low"
    level = result.get("level") or ((rule or {}).get("defaultConfiguration", {}) or {}).get("level") or "warning"
    return {"error": "high", "warning": "medium"}.get(level, "low")


def findings_metrics(args):
    sarifs = files(args.sarif)
    if not sarifs:
        return None
    counts = {"critical": 0, "high": 0, "medium": 0, "low": 0}
    for f in sarifs:
        with open(f, encoding="utf-8") as s:
            doc = json.load(s)
        for run in doc.get("runs", []):
            rules = {}
            driver = run.get("tool", {}).get("driver", {})
            for ext in [driver, *run.get("tool", {}).get("extensions", [])]:
                for rule in ext.get("rules", []) or []:
                    rules[rule.get("id")] = rule
            for result in run.get("results", []) or []:
                # Baseline-matched (unchanged) and suppressed findings are not new findings.
                if result.get("baselineState") in ("unchanged", "absent") or result.get("suppressions"):
                    continue
                level = severity(rules.get(result.get("ruleId")), result)
                if level:
                    counts[level] += 1
    ok = counts["critical"] + counts["high"] == 0
    return {"findings": {"category": args.category, "tool": args.tool, **counts}}, ok


def publish(args, kind, members, ok):
    run_id = os.environ.get("GITHUB_RUN_ID")
    attempt = os.environ.get("GITHUB_RUN_ATTEMPT")
    block = {"schema": SCHEMA, "step": args.step, "kind": kind}
    if run_id and run_id.isdigit():
        block["runId"] = int(run_id)
    if attempt and attempt.isdigit():
        block["runAttempt"] = int(attempt)
    block.update(members)
    name = f"metrics / {args.step}"
    summary = f"{MARKER}\n```json\n{json.dumps(block, separators=(',', ':'))}\n```\n"
    conclusion = "success" if ok else "failure"
    step_summary = os.environ.get("GITHUB_STEP_SUMMARY")
    if step_summary:
        try:
            with open(step_summary, "a", encoding="utf-8") as s:
                s.write(f"### {name}: {conclusion}\n\n{summary}\n")
        except OSError as e:
            print(f"::warning::{name}: job summary not written ({e})")
    body = {
        "name": name,
        "head_sha": os.environ.get("HEAD_SHA") or os.environ.get("GITHUB_SHA"),
        "status": "completed",
        "conclusion": conclusion,
        "output": {"title": f"{args.step}: {conclusion}", "summary": summary},
    }
    if args.dry_run:
        print(json.dumps(body, indent=2))
        return
    token, repo = os.environ.get("GITHUB_TOKEN"), os.environ.get("GITHUB_REPOSITORY")
    if not token or not repo or not body["head_sha"]:
        print(f"::notice::{name}: no GITHUB_TOKEN, GITHUB_REPOSITORY or head sha; check not written")
        return
    api = os.environ.get("GITHUB_API_URL", "https://api.github.com")
    try:
        request = urllib.request.Request(
            f"{api}/repos/{repo}/check-runs", data=json.dumps(body).encode(), method="POST",
            headers={"Authorization": f"Bearer {token}", "Accept": "application/vnd.github+json",
                     "X-GitHub-Api-Version": "2022-11-28", "Content-Type": "application/json"})
        with urllib.request.urlopen(request, timeout=30) as response:
            print(f"{name}: {conclusion} (check {json.load(response).get('id')})")
    except Exception as e:  # noqa: BLE001 - reports, never gates: no failure here may fail the build
        # A fork PR's token is read-only (403); the metrics are still in the job summary.
        print(f"::warning::{name}: check not written ({e})")


def main(argv=None):
    p = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = p.add_subparsers(dest="kind", required=True)

    def add(kind):
        s = sub.add_parser(kind)
        s.add_argument("--step", required=True)
        s.add_argument("--dry-run", action="store_true")
        return s

    t = add("tests")
    t.add_argument("--suite", required=True, choices=["unit", "integration", "acceptance"])
    t.add_argument("--trx", required=True, action="append")
    c = add("coverage")
    c.add_argument("--cobertura", required=True, action="append")
    c.add_argument("--baseline")
    w = add("warnings")
    w.add_argument("--log", required=True)
    w.add_argument("--warnings-as-errors", action="store_true")
    a = add("architecture")
    a.add_argument("--trx", required=True, action="append")
    a.add_argument("--class-contains", required=True)
    f = add("findings")
    f.add_argument("--category", required=True, choices=["security", "static-analysis"])
    f.add_argument("--tool")
    f.add_argument("--sarif", required=True, action="append")
    args = p.parse_args(argv)
    if len(args.step) > 100 or not re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9 ._()/-]*", args.step):
        p.error("--step: letters, digits, space . _ ( ) / - ; at most 100 characters")

    compute = {"tests": tests_metrics, "coverage": coverage_metrics, "warnings": warnings_metrics,
               "architecture": architecture_metrics, "findings": findings_metrics}[args.kind]
    try:
        result = compute(args)
    except (ET.ParseError, OSError, ValueError, KeyError) as e:
        print(f"::warning::metrics / {args.step}: inputs unreadable ({e}); check not written")
        return 0
    if result is None:
        print(f"::notice::metrics / {args.step}: no inputs found (the step did not run); check not written")
        return 0
    members, ok = result
    publish(args, args.kind, members, ok)
    return 0


if __name__ == "__main__":
    sys.exit(main())
