#!/usr/bin/env python3
"""Unit tests for build_metrics.py (run in CI next to the deploy-script checks): python3 scripts/ci/test_build_metrics.py"""
import contextlib
import io
import json
import os
import sys
import tempfile
import unittest

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import build_metrics  # noqa: E402

TRX = """<?xml version="1.0" encoding="utf-8"?>
<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Results>
    <UnitTestResult testId="a" outcome="Passed" /><UnitTestResult testId="b" outcome="Failed" /><UnitTestResult testId="c" outcome="Passed" />
  </Results>
  <TestDefinitions>
    <UnitTest id="a"><TestMethod className="App.Tests.Architecture.LayerTests" name="x" /></UnitTest>
    <UnitTest id="b"><TestMethod className="App.Tests.Architecture.NamingTests" name="y" /></UnitTest>
    <UnitTest id="c"><TestMethod className="App.Tests.OrderTests" name="z" /></UnitTest>
  </TestDefinitions>
  <ResultSummary outcome="Failed"><Counters total="1200" executed="1200" passed="1198" failed="2" error="0" timeout="0" aborted="0" notExecuted="3" inconclusive="0" /></ResultSummary>
</TestRun>"""

COBERTURA = '<?xml version="1.0"?><coverage line-rate="0.79" lines-covered="{c}" lines-valid="{v}"></coverage>'

SARIF = {"runs": [{"tool": {"driver": {"name": "CodeQL", "rules": [
    {"id": "cs/sql-injection", "properties": {"security-severity": "8.8"}},
    {"id": "cs/weak-crypto", "properties": {"security-severity": "9.1"}},
    {"id": "cs/log-forging", "properties": {"security-severity": "4.3"}},
    {"id": "style", "defaultConfiguration": {"level": "note"}},
    {"id": "cs/info", "properties": {"security-severity": "0.0"}}]}},
    "results": [{"ruleId": "cs/sql-injection"}, {"ruleId": "cs/weak-crypto"}, {"ruleId": "cs/log-forging"},
                {"ruleId": "style"}, {"ruleId": "cs/info"}, {"ruleId": "cs/sql-injection", "baselineState": "unchanged"},
                {"ruleId": "cs/sql-injection", "suppressions": [{"kind": "inSource"}]}]}]}


class BuildMetricsTests(unittest.TestCase):
    def setUp(self):
        self.dir = tempfile.TemporaryDirectory()
        self.addCleanup(self.dir.cleanup)
        os.environ.update({"GITHUB_RUN_ID": "77", "GITHUB_RUN_ATTEMPT": "2"})
        os.environ.pop("GITHUB_STEP_SUMMARY", None)

    def write(self, name, text):
        path = os.path.join(self.dir.name, name)
        with open(path, "w", encoding="utf-8") as f:
            f.write(text)
        return path

    def run_check(self, *argv):
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            self.assertEqual(0, build_metrics.main([*argv, "--dry-run"]))
        text = out.getvalue()
        if not text.lstrip().startswith("{"):
            return None, text
        body = json.loads(text)
        summary = body["output"]["summary"]
        self.assertTrue(summary.startswith(build_metrics.MARKER + "\n```json\n"))
        block = json.loads(summary.split("```json\n", 1)[1].split("\n```", 1)[0])
        self.assertEqual(("twin-build-metrics/v1", 77, 2), (block["schema"], block["runId"], block["runAttempt"]))
        return body, block

    def test_tests_sum_failures_and_skips(self):
        trx = self.write("a.trx", TRX)
        body, block = self.run_check("tests", "--step", "unit-tests", "--suite", "unit", "--trx", trx)
        self.assertEqual("metrics / unit-tests", body["name"])
        self.assertEqual("failure", body["conclusion"])
        self.assertEqual({"passed": 1198, "failed": 2, "skipped": 3}, block["tests"])
        self.assertEqual("unit", block["suite"])

    def test_architecture_counts_tests_in_matching_classes(self):
        trx = self.write("a.trx", TRX)
        body, block = self.run_check("architecture", "--step", "architecture", "--trx", trx, "--class-contains", ".Architecture.")
        self.assertEqual({"violations": 1, "rules": 2}, block["architecture"])
        self.assertEqual("failure", body["conclusion"])

    def test_coverage_against_baseline_uses_the_standard_arithmetic(self):
        a = self.write("a.cobertura.xml", COBERTURA.format(c=70, v=100))
        b = self.write("b.cobertura.xml", COBERTURA.format(c=88, v=100))
        baseline = self.write("coverage-baseline.json", '{"lineRate": 0.81}')
        body, block = self.run_check("coverage", "--step", "coverage", "--cobertura", a, "--cobertura", b, "--baseline", baseline)
        self.assertEqual({"linePercent": 79.0, "baselinePercent": 81.0}, block["coverage"])
        self.assertEqual("failure", body["conclusion"])
        body, block = self.run_check("coverage", "--step", "coverage", "--cobertura", b)
        self.assertEqual({"linePercent": 88.0, "baselinePercent": None}, block["coverage"])
        self.assertEqual("success", body["conclusion"])

    def test_warnings_count_distinct_diagnostics(self):
        log = self.write("compile.log", "\n".join([
            "/src/A.cs(1,1): warning CS0168: unused [/src/A.csproj]",
            "/src/A.cs(1,1): warning CS0168: unused [/src/B.csproj]",
            "/src/C.cs(2,2): error CA1707: underscores [/src/A.csproj]",
            "Build succeeded."]))
        body, block = self.run_check("warnings", "--step", "warnings", "--log", log, "--warnings-as-errors")
        self.assertEqual({"count": 2, "warningsAsErrors": True}, block["warnings"])
        self.assertEqual("failure", body["conclusion"])

    def test_findings_by_severity_skip_baselined_and_suppressed(self):
        sarif = self.write("codeql.sarif", json.dumps(SARIF))
        body, block = self.run_check("findings", "--step", "security-scan", "--category", "security", "--tool", "CodeQL", "--sarif", sarif)
        self.assertEqual({"category": "security", "tool": "CodeQL", "critical": 1, "high": 1, "medium": 1, "low": 1}, block["findings"])
        self.assertEqual("failure", body["conclusion"])

    def test_missing_inputs_write_nothing_and_never_fail(self):
        body, text = self.run_check("tests", "--step", "unit-tests", "--suite", "unit", "--trx", os.path.join(self.dir.name, "none*.trx"))
        self.assertIsNone(body)
        self.assertIn("no inputs found", text)
        broken = self.write("bad.trx", "<not-xml")
        body, text = self.run_check("tests", "--step", "unit-tests", "--suite", "unit", "--trx", broken)
        self.assertIsNone(body)
        self.assertIn("inputs unreadable", text)

    def test_an_unreachable_api_or_unwritable_summary_never_fails(self):
        trx = self.write("a.trx", TRX)
        os.environ.update({"GITHUB_TOKEN": "t", "GITHUB_REPOSITORY": "o/r", "HEAD_SHA": "abc",
                           "GITHUB_API_URL": "not-a-url", "GITHUB_STEP_SUMMARY": self.dir.name})
        self.addCleanup(lambda: [os.environ.pop(k, None) for k in ("GITHUB_TOKEN", "GITHUB_REPOSITORY", "HEAD_SHA", "GITHUB_API_URL", "GITHUB_STEP_SUMMARY")])
        out = io.StringIO()
        with contextlib.redirect_stdout(out):
            self.assertEqual(0, build_metrics.main(["tests", "--step", "unit-tests", "--suite", "unit", "--trx", trx]))
        self.assertIn("check not written", out.getvalue())
        self.assertIn("job summary not written", out.getvalue())

    def test_step_names_are_restricted(self):
        with contextlib.redirect_stderr(io.StringIO()), self.assertRaises(SystemExit):
            build_metrics.main(["warnings", "--step", "bad\nname", "--log", "x"])

    def test_job_summary_gets_the_same_block(self):
        os.environ["GITHUB_STEP_SUMMARY"] = os.path.join(self.dir.name, "summary.md")
        trx = self.write("a.trx", TRX)
        self.run_check("tests", "--step", "unit-tests", "--suite", "unit", "--trx", trx)
        with open(os.environ["GITHUB_STEP_SUMMARY"], encoding="utf-8") as s:
            self.assertIn(build_metrics.MARKER, s.read())


if __name__ == "__main__":
    unittest.main()
